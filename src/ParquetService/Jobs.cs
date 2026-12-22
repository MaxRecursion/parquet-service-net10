using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using ParquetService.Api;
using ParquetService.Convert;

namespace ParquetService;

internal sealed record Submission(Guid Id, Principal Client, string Format, string ContentType,
    string Options, string? Filename, string CorrelationId, string? IdempotencyKey)
{
    internal string InputKey => $"inputs/{Id}";
}

internal sealed record Job(Guid Id, string ClientId, string State, string CorrelationId, int Attempt,
    string? OutputKey, long? OutputBytes, DateTime? OutputDeletedAt, Dictionary<string, object?> Public,
    string InputKey, string? TraceParent, string? TraceState, string? ErrorCode, string[]? CommandLine,
    DateTime QueuedAt, DateTime? StartedAt, DateTime? FinishedAt)
{
    internal string Format => (string)Public["format"]!;

    internal static Job Read(NpgsqlDataReader row)
    {
        var id = (Guid)row["id"];
        string url = $"/v1/conversions/{id}";
        Dictionary<string, object?> fields = [];
        foreach (string name in PublicColumns)
            fields[name] = row[name] switch
            {
                DBNull => null,
                DateTime time => Log.Timestamp(time) + "Z",
                string json when name is "options" or "schema" => JsonElement.Parse(json),
                var value => value
            };
        fields["links"] = new { self = url, result = url + "/result" };
        if (row["error_code"] is string { Length: > 0 } code)
            fields["error"] = new
            {
                code,
                message = row["error_message"] as string,
                hint = row["error_hint"] as string,
                line = row["error_line"] as long?,
                column = row["error_column"] as string
            };
        return new(id, (string)row["client_id"], (string)row["state"], (string)row["correlation_id"],
            (int)row["attempt"], row["output_key"] as string, row["output_bytes"] as long?,
            row["output_deleted_at"] as DateTime?, fields, (string)row["input_key"],
            row["traceparent"] as string, row["tracestate"] as string, row["error_code"] as string,
            row["command"] is string args ? JsonSerializer.Deserialize<string[]>(args) : null,
            (DateTime)row["queued_at"], row["started_at"] as DateTime?, row["finished_at"] as DateTime?);
    }

    private static readonly string[] PublicColumns = [
        "id", "client_id", "state", "format", "filename", "options", "correlation_id", "input_bytes",
        "input_sha256", "output_bytes", "output_sha256", "rows", "schema", "attempt", "created_at",
        "queued_at", "started_at", "finished_at", "output_deleted_at"
    ];
}

internal sealed record Output(string Key, long Size, string Sha256, long Rows, string Schema);
internal sealed record Outcome(Output? Output = null, ConversionError? Error = null, bool Retry = false);

internal static class Jobs
{
    internal static readonly string Pod = Environment.GetEnvironmentVariable("HOSTNAME") ?? "local";
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);
    internal const string Columns = """
        id, client_id, state, format, filename, options, correlation_id, idempotency_key, traceparent,
        tracestate, input_key, input_bytes, input_sha256, output_key, output_bytes, output_sha256, rows,
        schema, error_code, error_message, error_hint, error_line, error_column, attempt, lease_until,
        worker, command, created_at, queued_at, started_at, finished_at, input_deleted_at,
        output_deleted_at, content_type
        """;

    internal static async Task<Job> CreateAsync(Db db, Submission input, long size, string sha256, long maxJobs)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(714128)", conn, tx);
        await gate.ExecuteNonQueryAsync();
        if (await Limits.ReplayAsync(conn, tx, input) is { } existing)
        {
            await tx.CommitAsync();
            return existing;
        }
        await Limits.CapacityAsync(conn, tx, input.Client, maxJobs);
        await using var insert = new NpgsqlCommand($"""
            INSERT INTO jobs (state, client_id, format, content_type, options, filename, idempotency_key,
                              id, correlation_id, traceparent, tracestate, input_key, input_bytes, input_sha256)
            VALUES ('QUEUED', @client_id, @format, @content_type, @options::jsonb, @filename, @idempotency_key,
                    @id, @correlation_id, @traceparent, @tracestate, @input_key, @input_bytes, @input_sha256)
            RETURNING {Columns}
            """, conn, tx);
        var p = insert.Parameters;
        p.AddWithValue("client_id", input.Client.Id);
        p.AddWithValue("format", input.Format);
        p.AddWithValue("content_type", input.ContentType);
        p.AddWithValue("options", NpgsqlDbType.Jsonb, input.Options);
        p.AddWithValue("filename", NpgsqlDbType.Text, (object?)input.Filename ?? DBNull.Value);
        p.AddWithValue("idempotency_key", NpgsqlDbType.Text, (object?)input.IdempotencyKey ?? DBNull.Value);
        p.AddWithValue("id", input.Id);
        p.AddWithValue("correlation_id", input.CorrelationId);
        var headers = Telemetry.Headers();
        foreach (var key in new[] { "traceparent", "tracestate" })
            p.AddWithValue(key, NpgsqlDbType.Text, (object?)headers.GetValueOrDefault(key) ?? DBNull.Value);
        p.AddWithValue("input_key", input.InputKey);
        p.AddWithValue("input_bytes", size);
        p.AddWithValue("input_sha256", sha256);
        Job job;
        await using (var row = await insert.ExecuteReaderAsync())
        {
            await row.ReadAsync();
            job = Job.Read(row);
        }
        await DispatchAsync(tx, job);
        await EventAsync(tx, job, "received", job.ClientId);
        await tx.CommitAsync();
        return job;
    }

    internal static Dictionary<string, string> DispatchHeaders(string correlationId, string? parent, string? state)
    {
        var headers = Telemetry.Headers();
        if (headers.Count == 0)
        {
            if (!string.IsNullOrEmpty(parent)) headers["traceparent"] = parent;
            if (!string.IsNullOrEmpty(state)) headers["tracestate"] = state;
        }
        headers["x-correlation-id"] = correlationId;
        return headers;
    }

    internal static async Task DispatchAsync(NpgsqlTransaction tx, Job job, TimeSpan delay = default,
        CancellationToken token = default)
    {
        bool queued = job.State == "QUEUED";
        var headers = DispatchHeaders(job.CorrelationId, job.TraceParent, job.TraceState);
        object payload = queued ? new { job_id = job.Id } : new
        {
            job_id = job.Id,
            client_id = job.ClientId,
            correlation_id = job.CorrelationId,
            state = job.State,
            rows = job.Public["rows"],
            error_code = job.ErrorCode,
            links = job.Public["links"]
        };
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO outbox (job_id, exchange, routing_key, payload, headers, available_at)
            VALUES (@job_id, @exchange, @routing_key, @payload::jsonb, @headers::jsonb, (now() + @delay))
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("job_id", job.Id);
        cmd.Parameters.AddWithValue("exchange", queued ? "" : "parquet.events");
        cmd.Parameters.AddWithValue("routing_key", queued ? "conversions" : "conversion." + job.State.ToLowerInvariant());
        cmd.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, Command.Json(payload));
        cmd.Parameters.AddWithValue("headers", NpgsqlDbType.Jsonb, Command.Json(headers));
        cmd.Parameters.AddWithValue("delay", delay);
        await cmd.ExecuteNonQueryAsync(token);
    }

    internal static async Task EventAsync(NpgsqlTransaction tx, Job job, string type, string actor, CancellationToken token = default)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO job_events (job_id, type, attempt, actor) VALUES (@job_id, @type, @attempt, @actor)
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("job_id", job.Id);
        cmd.Parameters.AddWithValue("type", type);
        cmd.Parameters.AddWithValue("attempt", job.Attempt);
        cmd.Parameters.AddWithValue("actor", actor);
        await cmd.ExecuteNonQueryAsync(token);
    }

    private static async Task<Job?> ReturningAsync(NpgsqlCommand cmd, CancellationToken token = default)
    {
        await using var reader = await cmd.ExecuteReaderAsync(token);
        return await reader.ReadAsync(token) ? Job.Read(reader) : null;
    }

    internal static async Task<string?> RequeueAsync(NpgsqlTransaction tx, Guid id)
    {
        await using var cmd = new NpgsqlCommand($"""
            UPDATE jobs SET state='QUEUED', error_code=NULL, error_message=NULL, error_hint=NULL, error_line=NULL,
                   error_column=NULL, worker=NULL, queued_at=now(), started_at=NULL, finished_at=NULL
             WHERE jobs.id = @id AND jobs.state = 'FAILED' AND jobs.input_deleted_at IS NULL
            RETURNING {Columns}
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("id", id);
        var job = await ReturningAsync(cmd);
        if (job == null) return null;
        await EventAsync(tx, job, "requeued", "admin");
        await DispatchAsync(tx, job);
        return job.InputKey;
    }

    internal static async Task<Job?> ClaimAsync(Db db, Guid id)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        // queued_at is also the earliest start time. A duplicate cannot skip backoff.
        await using var claim = new NpgsqlCommand($"""
            UPDATE jobs SET state='RUNNING', attempt=(jobs.attempt + 1), lease_until=(now() + @lease),
                   worker=@pod, started_at=now()
             WHERE jobs.id = @id AND jobs.state = 'QUEUED' AND jobs.queued_at <= now()
            RETURNING {Columns}
            """, conn, tx);
        claim.Parameters.AddWithValue("id", id);
        claim.Parameters.AddWithValue("lease", Lease);
        claim.Parameters.AddWithValue("pod", Pod);
        var job = await ReturningAsync(claim);
        if (job == null) return null;
        string format = job.Format;
        var options = (JsonElement)job.Public["options"]!;
        var raw = options.EnumerateObject().ToDictionary(p => p.Name,
            p => p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString()! : p.Value.GetRawText());
        var args = Command.CommandArgs("input", format, "output.parquet", "report.json",
            Options.Parse(format, raw), id.ToString(), (string)job.Public["input_sha256"]!, Command.DefaultMemoryLimit(), 2);
        await EventAsync(tx, job, "started", Pod);
        await using var update = new NpgsqlCommand(
            $"UPDATE jobs SET command=@command::jsonb WHERE jobs.id = @id RETURNING {Columns}", conn, tx);
        update.Parameters.AddWithValue("command", NpgsqlDbType.Jsonb, Command.Json(args));
        update.Parameters.AddWithValue("id", id);
        var claimed = await ReturningAsync(update);
        await tx.CommitAsync();
        return claimed;
    }

    private const string Running = " WHERE jobs.id = @id AND jobs.attempt = @attempt AND jobs.state = 'RUNNING'";

    internal static async Task<bool> RenewAsync(Db db, Job job, CancellationToken token = default)
    {
        await using var conn = await db.OpenConnectionAsync(token);
        await using var cmd = new NpgsqlCommand("UPDATE jobs SET lease_until=(now() + @lease)" + Running, conn);
        cmd.Parameters.AddWithValue("lease", Lease);
        cmd.Parameters.AddWithValue("id", job.Id);
        cmd.Parameters.AddWithValue("attempt", job.Attempt);
        return await cmd.ExecuteNonQueryAsync(token) == 1;
    }

    internal static async Task<bool> FinishAsync(NpgsqlTransaction tx, Job job, Outcome result,
        CancellationToken token = default)
    {
        bool queued = result.Retry && job.Attempt < 3;
        string state = queued ? "QUEUED" : result.Error == null ? "SUCCEEDED" : "FAILED";
        var delay = TimeSpan.FromSeconds(queued ? 30 * job.Attempt : 0);
        const string update = "UPDATE jobs SET state=@state, lease_until=NULL, ";
        const string returning = Running + " RETURNING " + Columns;
        await using var cmd = new NpgsqlCommand("", tx.Connection, tx);
        var p = cmd.Parameters;
        p.AddWithValue("id", job.Id);
        p.AddWithValue("attempt", job.Attempt);
        p.AddWithValue("state", state);
        if (queued)
        {
            cmd.CommandText = update + "queued_at=(now() + @backoff)" + returning;
            p.AddWithValue("backoff", delay);
        }
        else if (result.Error is { } error)
        {
            cmd.CommandText = update + """
                finished_at=now(), error_code=@code, error_message=@message, error_hint=@hint,
                error_line=@line, error_column=@column
                """ + returning;
            p.AddWithValue("code", error.Code);
            p.AddWithValue("message", error.Message);
            p.AddWithValue("hint", error.Hint);
            p.AddWithValue("line", NpgsqlDbType.Bigint, (object?)error.Line ?? DBNull.Value);
            p.AddWithValue("column", NpgsqlDbType.Text, (object?)error.Column ?? DBNull.Value);
        }
        else
        {
            var output = result.Output!;
            cmd.CommandText = update + """
                finished_at=now(), output_key=@key, output_sha256=@sha, output_bytes=@bytes,
                rows=@rows, schema=@schema::jsonb
                """ + returning;
            p.AddWithValue("key", output.Key);
            p.AddWithValue("sha", output.Sha256);
            p.AddWithValue("bytes", output.Size);
            p.AddWithValue("rows", output.Rows);
            p.AddWithValue("schema", NpgsqlDbType.Jsonb, output.Schema);
        }
        var saved = await ReturningAsync(cmd, token);
        if (saved == null) return false;
        string outcome = saved.State.ToLowerInvariant();
        if (saved.FinishedAt is DateTime finished)
            Telemetry.Finished(finished - saved.StartedAt!.Value, saved.Format, outcome);
        if (Telemetry.Ids != null) Log.Write("parquet_service", "INFO", outcome);
        if (state == "FAILED") Telemetry.Failed(saved.ErrorCode!);
        if (state == "SUCCEEDED") await EventAsync(tx, saved, "converted", Pod, token);
        await EventAsync(tx, saved, queued ? "requeued" : outcome, Pod, token);
        await DispatchAsync(tx, saved, delay, token);
        return true;
    }

    // Close the reader before writing on the same connection. Locks last until commit.
    internal static async Task<List<Job>> LockedAsync(NpgsqlCommand cmd)
    {
        List<Job> jobs = [];
        await using var rows = await cmd.ExecuteReaderAsync();
        while (await rows.ReadAsync()) jobs.Add(Job.Read(rows));
        return jobs;
    }

    internal static async Task RecoverAsync(Db db, bool empty)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var expired = new NpgsqlCommand($"""
            SELECT {Columns} FROM jobs WHERE jobs.state = 'RUNNING' AND jobs.lease_until < now() FOR UPDATE SKIP LOCKED
            """, conn, tx);
        foreach (var job in await LockedAsync(expired))
            await FinishAsync(tx, job, new(Error: new("attempts_exhausted",
                "The worker lease expired three times.", "Check worker health."), Retry: true));
        if (empty)
        {
            await using var stale = new NpgsqlCommand($"""
                SELECT {Columns} FROM jobs
                 WHERE jobs.state = 'QUEUED'
                   AND NOT (EXISTS (SELECT outbox.id FROM outbox
                                     WHERE outbox.job_id = jobs.id
                                       AND (outbox.sent_at IS NULL OR outbox.sent_at >= now() - @minute)))
                FOR UPDATE SKIP LOCKED
                """, conn, tx);
            stale.Parameters.AddWithValue("minute", TimeSpan.FromMinutes(1));
            foreach (var job in await LockedAsync(stale)) await DispatchAsync(tx, job);
        }
        await tx.CommitAsync();
    }

    private const string Visible = $"""
        SELECT {Columns} FROM jobs
        WHERE (jobs.client_id = @owner
               OR jobs.client_id IN (SELECT read_grants.owner_id FROM read_grants WHERE read_grants.reader_id = @owner))
        """;

    internal static async Task<Job> LookupAsync(Db db, string owner, Guid id)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(Visible + " AND jobs.id = @job_id", conn);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("job_id", id);
        await using var row = await cmd.ExecuteReaderAsync();
        return await row.ReadAsync() ? Job.Read(row) : throw new ConversionError("not_found");
    }

    internal static async Task<object> HistoryAsync(Db db, string owner, int limit, Guid? cursor)
    {
        const string order = " ORDER BY jobs.id DESC LIMIT @limit + 1";
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand(cursor == null ? Visible + order : Visible + " AND jobs.id < @cursor" + order, conn);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("limit", limit);
        if (cursor != null) cmd.Parameters.AddWithValue("cursor", cursor.Value);
        await using var row = await cmd.ExecuteReaderAsync();
        List<Job> jobs = [];
        while (await row.ReadAsync()) jobs.Add(Job.Read(row));
        return new { items = jobs.Take(limit).Select(j => j.Public), next_cursor = jobs.Count > limit ? jobs[limit - 1].Id : (Guid?)null };
    }
}
