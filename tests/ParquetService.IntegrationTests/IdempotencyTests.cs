using System.Net.Sockets;
using System.Text.Json;
using Npgsql;

namespace ParquetService.IntegrationTests;

[Collection("Before consumers")]
public sealed class IdempotencyTests(Services services) : ApiFixture(services)
{
    private const string Batch = "Idempotency-Key: batch-1\r\n";
    private const string Conflict = "idempotency_key_reused";

    [Fact]
    public async Task Idempotency()
    {
        await stack.SqlAsync("UPDATE clients SET max_unfinished_jobs=1, submissions_per_minute=1 WHERE id=$1", owner);
        api.DefaultRequestHeaders.Add("Idempotency-Key", "batch-1");
        using var first = await PostAsync();
        var job = await JsonAsync(first, 202);
        Assert.False(first.Headers.Contains("Idempotent-Replayed"));
        const string debit = "SELECT refilled_at FROM rate_buckets WHERE client_id=$1 AND bucket='submit'";
        var charged = await stack.SqlAsync(debit, owner);
        using var replay = await PostAsync(data: "another body");
        Assert.True(JsonElement.DeepEquals(job, await JsonAsync(replay, 202)));
        Assert.Equal("true", Assert.Single(replay.Headers.GetValues("Idempotent-Replayed")));
        Assert.True(replay.Headers.ConnectionClose);
        Assert.Equal(first.Headers.Location, replay.Headers.Location);
        await ProblemAsync(await PostAsync("?types=text"), 422, Conflict);
        await ProblemAsync(await PostAsync("?filename="), 422, Conflict);
        await ProblemAsync(await PostAsync(media: "application/json"), 422, Conflict);
        await ProblemAsync(await PostAsync(media: "text/csv; charset=utf-8"), 422, Conflict);
        var raw = await FirstResponseAsync(202, size: 17825793, extra: Batch + "Idempotency-Key: ignored\r\n");
        Assert.True(JsonElement.DeepEquals(job, raw));
        await FirstResponseAsync(422, Conflict, 17825793, "?delimiter=tab", extra: Batch);
        Assert.Equal(charged, await stack.SqlAsync(debit, owner));
        using var another = await stack.ClientAsync();
        another.DefaultRequestHeaders.Add("Idempotency-Key", "batch-1");
        Assert.NotEqual(job.GetProperty("id").GetGuid(), (await Services.SubmitAsync(another)).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task KeyValidationBeforeSize()
    {
        foreach (string key in new[] { "", "a\u00adb", "a\u00a0b", new string('x', 256) })
            await FirstResponseAsync(400, "invalid_option", 17825793, extra: $"Idempotency-Key: {key}\r\n");
        Assert.Null(await stack.SqlAsync("SELECT tokens FROM rate_buckets WHERE client_id=$1", owner));
        string valid = new('é', 255);
        using var socket = new TcpClient();
        string header = $"Idempotency-Key: {valid}\r\n";
        await SendHeadersAsync(socket, 5, "?types=text&header=false", extra: header);
        await ReadResponseAsync(socket, 100);
        await socket.GetStream().WriteAsync("id\n1\n"u8.ToArray(), Token);
        var (job, replay) = await ReadResponseAsync(socket, 202);
        Assert.False(replay);
        var id = job.GetProperty("id").GetGuid();
        Assert.Equal(valid, await stack.SqlAsync("UPDATE jobs SET state='FAILED' WHERE id=$1 RETURNING idempotency_key", id));
        var updated = await FirstResponseAsync(202, query: "?header=false&types=text", extra: header);
        Assert.Equal("FAILED", updated.GetProperty("state").GetString());
        Assert.Equal(id, updated.GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task ConcurrentSubmission()
    {
        await stack.SqlAsync("UPDATE clients SET max_unfinished_jobs=1 WHERE id=$1", owner);
        var before = await InputsAsync();
        var sockets = Enumerable.Range(0, 4).Select(_ => new TcpClient()).ToArray();
        try
        {
            // Hold every request mid-body, past preflight, before allowing any receipt.
            foreach (var socket in sockets)
            {
                await SendHeadersAsync(socket, 5, extra: Batch);
                await ReadResponseAsync(socket, 100);
                await socket.GetStream().WriteAsync("id\n"u8.ToArray(), Token);
            }
            var results = await Task.WhenAll(sockets.Select(async socket =>
            {
                await socket.GetStream().WriteAsync("1\n"u8.ToArray(), Token);
                return await ReadResponseAsync(socket, 202);
            }));
            var id = Assert.Single(results.Select(r => r.Body.GetProperty("id").GetGuid()).Distinct());
            Assert.Equal(3, results.Count(r => r.Replayed));
            Assert.Equal($"inputs/{id}", Assert.Single((await InputsAsync()).Except(before)));
            Assert.Equal(1L, await stack.SqlAsync("SELECT count(*) FROM jobs WHERE client_id=$1 AND idempotency_key='batch-1'", owner));
            Assert.Equal(true, await stack.SqlAsync("SELECT count(*)=1 AND bool_and(type='received') FROM job_events WHERE job_id=$1", id));
            Assert.Equal(true, await stack.SqlAsync("SELECT count(*)=1 AND bool_and(exchange='' AND routing_key='conversions') FROM outbox WHERE job_id=$1", id));
        }
        finally { foreach (var socket in sockets) socket.Dispose(); }
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(1, 35)]
    public async Task ReceiptsWaitForAdvisoryLock(int count, int holdSeconds)
    {
        await using var conn = await stack.DbSource.OpenConnectionAsync(Token);
        await using var gate = new NpgsqlCommand("SELECT pg_advisory_lock(714128)", conn);
        var sockets = Enumerable.Range(0, count).Select(_ => new TcpClient()).ToArray();
        try
        {
            await gate.ExecuteNonQueryAsync(Token);
            try
            {
                foreach (var socket in sockets)
                {
                    await SendHeadersAsync(socket, 5, extra: Batch);
                    await ReadResponseAsync(socket, 100);
                    await socket.GetStream().WriteAsync("id\n1\n"u8.ToArray(), Token);
                }
                const string waiters = """
                    SELECT count(*) FROM pg_locks WHERE locktype='advisory' AND classid=0
                      AND objid=714128 AND objsubid=1 AND NOT granted
                    """;
                for (int i = 0; (long)(await stack.SqlAsync(waiters))! != count; i++)
                {
                    Assert.True(i < 100, "Receipts did not reach the advisory lock.");
                    await Task.Delay(100, Token);
                }
                if (holdSeconds > 0)
                {
                    await Task.Delay(TimeSpan.FromSeconds(holdSeconds), Token);
                    Assert.Equal(1L, await stack.SqlAsync(waiters));
                }
            }
            finally
            {
                gate.CommandText = "SELECT pg_advisory_unlock(714128)";
                Assert.Equal(true, await gate.ExecuteScalarAsync(CancellationToken.None));
            }
            var responses = await Task.WhenAll(sockets.Select(socket => ReadResponseAsync(socket, 202)));
            var id = Assert.Single(responses.Select(r => r.Body.GetProperty("id").GetGuid()).Distinct());
            Assert.Equal(count - 1, responses.Count(r => r.Replayed));
            Assert.Equal(true, await stack.SqlAsync(
                "SELECT count(*)=1 AND bool_and(id=$2) FROM jobs WHERE client_id=$1", owner, id));
        }
        finally { foreach (var socket in sockets) socket.Dispose(); }
    }

    [Theory]
    [InlineData(429, "too_many_unfinished_jobs")]
    [InlineData(422, Conflict)]
    [InlineData(503, "service_busy")]
    public async Task RejectedReceiptDeletesItsInput(int status, string code)
    {
        await stack.SqlAsync("UPDATE clients SET max_unfinished_jobs=1 WHERE id=$1", owner);
        using var socket = new TcpClient();
        await SendHeadersAsync(socket, 5, "?filename=original", extra: Batch);
        await ReadResponseAsync(socket, 100);
        string? other = null;
        try
        {
            if (code == "service_busy") other = await FillCapacityAsync();
            else
            {
                if (code == Conflict) api.DefaultRequestHeaders.Add("Idempotency-Key", "batch-1");
                await JobAsync();
            }
            var before = await InputsAsync();
            await socket.GetStream().WriteAsync("id\n1\n"u8.ToArray(), Token);
            await ReadResponseAsync(socket, status, code);
            Assert.Equal(before, await InputsAsync());
        }
        finally
        {
            if (other != null) await stack.SqlAsync("DELETE FROM jobs WHERE client_id=$1", other);
        }
    }
}
