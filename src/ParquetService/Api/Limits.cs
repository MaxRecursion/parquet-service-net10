using System.Text.Json;
using Npgsql;
using ParquetService.Convert;

namespace ParquetService.Api;

internal static class Limits
{
    internal static int RetryAfter(double tokens, int rate) => (int)Math.Ceiling(-tokens * 60 / rate);

    internal static async Task ConsumeAsync(Db db, string client, string bucket, int rate)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO rate_buckets AS b VALUES (@client, @bucket, @rate - 1, now())
            ON CONFLICT (client_id,bucket) DO UPDATE SET
              tokens=least(@rate,b.tokens+greatest(0,extract(epoch FROM now()-b.refilled_at))*@rate/60.0)-1,
              refilled_at=greatest(b.refilled_at,now())
            RETURNING tokens
            """, conn, tx);
        cmd.Parameters.AddWithValue("client", client);
        cmd.Parameters.AddWithValue("bucket", bucket);
        cmd.Parameters.AddWithValue("rate", rate);
        double tokens = (double)(await cmd.ExecuteScalarAsync())!;
        // Disposing without commit rolls back both the debit and the refill timestamp.
        if (tokens < 0) throw new ConversionError("rate_limited", retry: RetryAfter(tokens, rate));
        await tx.CommitAsync();
    }

    internal static bool PrintableKey(string key) => key.Length is > 0 and <= 255 &&
        key.All(c => c is >= ' ' and <= '~' or >= '\u00a1' and <= '\u00ac' or >= '\u00ae' and <= '\u00ff');

    internal static async Task<Job?> CheckAsync(Db db, Submission input, HttpRequest request, long maxBytes, long maxJobs)
    {
        await using var conn = await db.OpenConnectionAsync();
        if (await ReplayAsync(conn, null, input) is { } job) return job;
        if ((request.ContentLength ?? 0) > maxBytes) throw new ConversionError("body_too_large");
        await CapacityAsync(conn, null, input.Client, maxJobs);
        return null;
    }

    internal static async Task<Job?> ReplayAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Submission input)
    {
        if (input.IdempotencyKey is not { } key) return null;
        if (!PrintableKey(key)) throw new ConversionError("invalid_option");
        await using var cmd = new NpgsqlCommand($"""
            SELECT {Jobs.Columns} FROM jobs WHERE jobs.client_id = @client_id AND jobs.idempotency_key = @key
            """, conn, tx);
        cmd.Parameters.AddWithValue("client_id", input.Client.Id);
        cmd.Parameters.AddWithValue("key", key);
        await using var row = await cmd.ExecuteReaderAsync();
        if (!await row.ReadAsync()) return null;
        var job = Job.Read(row);
        if (row["content_type"] as string != input.ContentType || row["filename"] as string != input.Filename ||
            !JsonElement.DeepEquals((JsonElement)job.Public["options"]!, JsonElement.Parse(input.Options)))
            throw new ConversionError("idempotency_key_reused");
        return job;
    }

    internal static async Task CapacityAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Principal client, long maxJobs)
    {
        await using var cmd = new NpgsqlCommand("""
            SELECT count(*), count(*) FILTER (WHERE jobs.client_id = @client)
            FROM jobs WHERE jobs.state IN ('QUEUED','RUNNING')
            """, conn, tx);
        cmd.Parameters.AddWithValue("client", client.Id);
        await using var row = await cmd.ExecuteReaderAsync();
        await row.ReadAsync();
        if (row.GetInt64(1) >= client.Maximum) throw new ConversionError("too_many_unfinished_jobs");
        if (row.GetInt64(0) >= maxJobs) throw new ConversionError("service_busy");
    }
}
