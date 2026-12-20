using System.Text.Json;
using Npgsql;
using NpgsqlTypes;
using ParquetService.Convert;

namespace ParquetService;

internal sealed record Submission(Guid Id, string Client, string Format, string ContentType,
    Options Options, string? Filename, string CorrelationId)
{
    internal string InputKey => $"inputs/{Id}";
}

internal sealed record Job(Guid Id, string ClientId, string State, string CorrelationId, int Attempt,
    string? OutputKey, long? OutputBytes, DateTime? OutputDeletedAt, Dictionary<string, object?> Public)
{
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
            row["output_deleted_at"] as DateTime?, fields);
    }

    private static readonly string[] PublicColumns = [
        "id", "client_id", "state", "format", "filename", "options", "correlation_id", "input_bytes",
        "input_sha256", "output_bytes", "output_sha256", "rows", "schema", "attempt", "created_at",
        "queued_at", "started_at", "finished_at", "output_deleted_at"
    ];
}

internal static class Jobs
{
    internal static async Task<Job> CreateAsync(NpgsqlDataSource db, Submission input, long size, string sha256)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(714128)", conn, tx);
        await gate.ExecuteNonQueryAsync();
        // Phase d rechecks replay and capacity here, under the lock.
        await using var insert = new NpgsqlCommand("""
            INSERT INTO jobs (state, client_id, format, content_type, options, filename, idempotency_key,
                              id, correlation_id, traceparent, tracestate, input_key, input_bytes, input_sha256)
            VALUES ('QUEUED', @client_id, @format, @content_type, @options::jsonb, @filename, @idempotency_key,
                    @id, @correlation_id, @traceparent, @tracestate, @input_key, @input_bytes, @input_sha256)
            RETURNING *
            """, conn, tx);
        var p = insert.Parameters;
        p.AddWithValue("client_id", input.Client);
        p.AddWithValue("format", input.Format);
        p.AddWithValue("content_type", input.ContentType);
        p.AddWithValue("options", NpgsqlDbType.Jsonb, Command.Json(input.Options.AsJson()));
        p.AddWithValue("filename", NpgsqlDbType.Text, (object?)input.Filename ?? DBNull.Value);
        p.AddWithValue("idempotency_key", NpgsqlDbType.Text, DBNull.Value);
        p.AddWithValue("id", input.Id);
        p.AddWithValue("correlation_id", input.CorrelationId);
        p.AddWithValue("traceparent", NpgsqlDbType.Text, DBNull.Value);
        p.AddWithValue("tracestate", NpgsqlDbType.Text, DBNull.Value);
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

    internal static async Task DispatchAsync(NpgsqlTransaction tx, Job job)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO outbox (job_id, exchange, routing_key, payload, headers, available_at)
            VALUES (@id, '', 'conversions', @payload::jsonb, @headers::jsonb, now() + interval '0 seconds')
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("id", job.Id);
        cmd.Parameters.AddWithValue("payload", NpgsqlDbType.Jsonb, Command.Json(new { job_id = job.Id }));
        cmd.Parameters.AddWithValue("headers", NpgsqlDbType.Jsonb,
            Command.Json(new Dictionary<string, string> { ["x-correlation-id"] = job.CorrelationId }));
        await cmd.ExecuteNonQueryAsync();
    }

    internal static async Task EventAsync(NpgsqlTransaction tx, Job job, string type, string actor)
    {
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO job_events (job_id, type, attempt, actor) VALUES (@job_id, @type, @attempt, @actor)
            """, tx.Connection, tx);
        cmd.Parameters.AddWithValue("job_id", job.Id);
        cmd.Parameters.AddWithValue("type", type);
        cmd.Parameters.AddWithValue("attempt", job.Attempt);
        cmd.Parameters.AddWithValue("actor", actor);
        await cmd.ExecuteNonQueryAsync();
    }

    private const string Visible = """
        SELECT jobs.* FROM jobs
        WHERE (jobs.client_id = @owner
               OR jobs.client_id IN (SELECT read_grants.owner_id FROM read_grants WHERE read_grants.reader_id = @owner))
        """;

    internal static async Task<Job> LookupAsync(NpgsqlDataSource db, string owner, Guid id)
    {
        await using var cmd = db.CreateCommand(Visible + " AND jobs.id = @job_id");
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("job_id", id);
        await using var row = await cmd.ExecuteReaderAsync();
        return await row.ReadAsync() ? Job.Read(row) : throw new ConversionError("not_found");
    }

    internal static async Task<object> HistoryAsync(NpgsqlDataSource db, string owner, int limit, Guid? cursor)
    {
        const string order = " ORDER BY jobs.id DESC LIMIT @limit + 1";
        await using var cmd = db.CreateCommand(cursor == null ? Visible + order : Visible + " AND jobs.id < @cursor" + order);
        cmd.Parameters.AddWithValue("owner", owner);
        cmd.Parameters.AddWithValue("limit", limit);
        if (cursor != null) cmd.Parameters.AddWithValue("cursor", cursor.Value);
        await using var row = await cmd.ExecuteReaderAsync();
        List<Job> jobs = [];
        while (await row.ReadAsync()) jobs.Add(Job.Read(row));
        return new { items = jobs.Take(limit).Select(j => j.Public), next_cursor = jobs.Count > limit ? jobs[limit - 1].Id : (Guid?)null };
    }
}
