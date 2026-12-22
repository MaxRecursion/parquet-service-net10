using Amazon.S3;
using Npgsql;
using RabbitMQ.Client;

namespace ParquetService;

internal sealed class Housekeeper(Db db, IAmazonS3 s3, string bucket) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
        var connect = Messaging.ConnectAsync("housekeeper", stoppingToken);
        var maintenance = Task.WhenAll(
            LoopAsync(15, LeasesAsync, shutdown.Token),
            LoopAsync(600, () => SweepAsync(db, s3, bucket), shutdown.Token));
        try
        {
            // Connect and declare outside the retry loop so a fatal startup error reaches the host.
            await using var connection = await connect;
            var publisher = await Messaging.OpenAsync(connection, stoppingToken);
            await LoopAsync(1, async () =>
            {
                if (!publisher.IsOpen && connection.IsOpen)
                {
                    await publisher.DisposeAsync();
                    publisher = await Messaging.OpenAsync(connection, stoppingToken);
                }
                await RelayAsync(db, publisher, stoppingToken);
            }, stoppingToken);
        }
        finally
        {
            await shutdown.CancelAsync();
            await maintenance.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }

        async Task LeasesAsync()
        {
            bool empty = false;
            if (connect.IsCompletedSuccessfully)
            {
                var connection = await connect;
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
                timeout.CancelAfter(TimeSpan.FromSeconds(5));
                try
                {
                    await Messaging.WaitForRecoveryAsync(connection, timeout.Token);
                    var ready = CountAsync("conversions");
                    if (await CountAsync("conversions.dead") is uint dead) Telemetry.Dead.Record(dead);
                    empty = await ready == 0;
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    Log.Write(logger: "parquet_service", message: "TimeoutError");
                }

                // A passive 404 closes the channel. Neither count depends on the other.
                async Task<uint?> CountAsync(string queue)
                {
                    try
                    {
                        await using var probe = await connection.CreateChannelAsync(cancellationToken: timeout.Token);
                        return (await probe.QueueDeclarePassiveAsync(queue, timeout.Token)).MessageCount;
                    }
                    catch (Exception error) when (error is OperationCanceledException or TimeoutException)
                    {
                        if (!shutdown.IsCancellationRequested) Log.Write(logger: "parquet_service", message: "TimeoutError");
                        return null;
                    }
                    catch (Exception error)
                    {
                        Messaging.Error(error);
                        return null;
                    }
                }
            }
            await Jobs.RecoverAsync(db, empty);
            await GaugesAsync(db);
        }
    }

    private static async Task GaugesAsync(Db db)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("SELECT jobs.state, count(*) FROM jobs GROUP BY jobs.state", conn);
        Dictionary<string, long> counts = [];
        await using (var rows = await cmd.ExecuteReaderAsync())
            while (await rows.ReadAsync()) counts.Add(rows.GetString(0), rows.GetInt64(1));
        foreach (var state in new[] { "QUEUED", "RUNNING", "SUCCEEDED", "FAILED" })
            Telemetry.Count(counts.GetValueOrDefault(state), state);

        static double Age(object? oldest) => oldest is DateTime time ? Math.Max(0, (DateTime.UtcNow - time).TotalSeconds) : 0;
        cmd.CommandText = "SELECT min(jobs.queued_at) FROM jobs WHERE jobs.state = 'QUEUED'";
        Telemetry.Queued.Record(Age(await cmd.ExecuteScalarAsync()));
        cmd.CommandText = "SELECT min(outbox.created_at) FROM outbox WHERE outbox.sent_at IS NULL";
        Telemetry.Unsent.Record(Age(await cmd.ExecuteScalarAsync()));
    }

    private static async Task LoopAsync(int seconds, Func<Task> work, CancellationToken stop)
    {
        while (!stop.IsCancellationRequested)
        {
            try { await work(); }
            catch (Exception error) when (!stop.IsCancellationRequested) { Messaging.Error(error); }
            await Task.Delay(TimeSpan.FromSeconds(seconds), stop);
        }
    }

    internal static async Task RelayAsync(Db db, IChannel channel, CancellationToken stop)
    {
        await using var conn = await db.OpenConnectionAsync(stop);
        await using var tx = await conn.BeginTransactionAsync(stop);
        await using var ready = new NpgsqlCommand("""
            SELECT outbox.id, outbox.job_id, outbox.exchange, outbox.routing_key, outbox.payload, outbox.headers,
                   outbox.created_at, outbox.available_at, outbox.sent_at, outbox.last_error, jobs.client_id
              FROM outbox JOIN jobs ON jobs.id = outbox.job_id
             WHERE outbox.sent_at IS NULL AND outbox.available_at <= now()
             ORDER BY outbox.id
             LIMIT 100 FOR UPDATE OF outbox SKIP LOCKED
            """, conn, tx);
        List<Delivery> batch = [];
        await using (var rows = await ready.ExecuteReaderAsync(stop))
            while (await rows.ReadAsync(stop))
                batch.Add(new(rows.GetInt64(0), rows.GetString(2), rows.GetString(3), rows.GetString(4), rows.GetString(5),
                    rows.GetGuid(1), rows.GetString(10)));

        foreach (var row in batch)
        {
            await using var update = new NpgsqlCommand("UPDATE outbox SET sent_at=now(), last_error=NULL WHERE outbox.id = @id", conn, tx);
            update.Parameters.AddWithValue("id", row.Id);
            try { await Messaging.PublishAsync(channel, row, stop); }
            catch (Exception error) when (!stop.IsCancellationRequested)
            {
                update.CommandText = "UPDATE outbox SET available_at=(now() + @five), last_error=@error WHERE outbox.id = @id";
                update.Parameters.AddWithValue("five", TimeSpan.FromSeconds(5));
                update.Parameters.AddWithValue("error", error.GetType().Name);
                await update.ExecuteNonQueryAsync(stop);
                break;
            }
            await update.ExecuteNonQueryAsync(stop);
        }
        await tx.CommitAsync(stop);
    }

    internal static Guid? OrphanId(string key)
    {
        try { return Convert.PyCompat.Uuid(key.Split('/')[1]); }
        catch (FormatException) { return null; }
    }

    internal static async Task SweepAsync(Db db, IAmazonS3 s3, string bucket)
    {
        var now = DateTime.UtcNow;
        var week = now.AddDays(-7);
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var gate = new NpgsqlCommand("SELECT pg_try_advisory_xact_lock(714127)", conn, tx);
        if (await gate.ExecuteScalarAsync() is not true) return;
        foreach (bool input in new[] { true, false })
        {
            await using var expired = new NpgsqlCommand(input ? $"""
                SELECT {Jobs.Columns} FROM jobs
                 WHERE (jobs.finished_at < @week OR jobs.state = 'SUCCEEDED' AND jobs.finished_at < @day)
                   AND jobs.input_key IS NOT NULL AND jobs.input_deleted_at IS NULL FOR UPDATE SKIP LOCKED
                """ : $"""
                SELECT {Jobs.Columns} FROM jobs
                 WHERE jobs.finished_at < @week AND jobs.output_key IS NOT NULL AND jobs.output_deleted_at IS NULL
                FOR UPDATE SKIP LOCKED
                """, conn, tx);
            expired.Parameters.AddWithValue("week", week);
            if (input) expired.Parameters.AddWithValue("day", now.AddDays(-1));
            foreach (var job in await Jobs.LockedAsync(expired))
            {
                await s3.DeleteObjectAsync(bucket, input ? job.InputKey : job.OutputKey!);
                await using var mark = new NpgsqlCommand(input
                    ? "UPDATE jobs SET input_deleted_at=@now WHERE jobs.id = @id"
                    : "UPDATE jobs SET output_deleted_at=@now WHERE jobs.id = @id", conn, tx);
                mark.Parameters.AddWithValue("now", now);
                mark.Parameters.AddWithValue("id", job.Id);
                await mark.ExecuteNonQueryAsync();
                await Jobs.EventAsync(tx, job, "expired", Jobs.Pod);
            }

            var objects = s3.Paginators.ListObjectsV2(new() { BucketName = bucket, Prefix = input ? "inputs/" : "results/" });
            await foreach (var obj in objects.S3Objects)
            {
                if (!(obj.LastModified < now.AddHours(-1)) || OrphanId(obj.Key) is not Guid id) continue;
                await using var owner = new NpgsqlCommand(input
                    ? "SELECT jobs.id FROM jobs WHERE jobs.id = @uid AND jobs.input_key = @key"
                    : "SELECT jobs.id FROM jobs WHERE jobs.id = @uid AND jobs.output_key = @key", conn, tx);
                owner.Parameters.AddWithValue("uid", id);
                owner.Parameters.AddWithValue("key", obj.Key);
                if (await owner.ExecuteScalarAsync() == null) await s3.DeleteObjectAsync(bucket, obj.Key);
            }
        }
        var uploads = s3.Paginators.ListMultipartUploads(new() { BucketName = bucket });
        await foreach (var upload in uploads.Uploads)
            if (upload.Initiated < now.AddDays(-1))
                await s3.AbortMultipartUploadAsync(bucket, upload.Key, upload.UploadId);
        await using var purge = new NpgsqlCommand("DELETE FROM outbox WHERE outbox.sent_at < @week", conn, tx);
        purge.Parameters.AddWithValue("week", week);
        await purge.ExecuteNonQueryAsync();
        await tx.CommitAsync();
    }
}
