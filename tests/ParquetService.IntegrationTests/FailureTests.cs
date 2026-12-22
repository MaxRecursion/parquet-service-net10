using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using RabbitMQ.Client;
using static ParquetService.IntegrationTests.Services;

namespace ParquetService.IntegrationTests;

public sealed partial class FailureTests(Services stack) : IClassFixture<Services>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;

    [Fact]
    public async Task BrokenLine()
    {
        using var api = await stack.ClientAsync();
        var id = (await SubmitAsync(api, "id,cost\n1,10\n2,private,extra\n")).GetProperty("id").GetGuid();
        var job = await WaitAsync(api, id);
        Assert.Equal("FAILED", job.GetProperty("state").GetString());
        Assert.Equal(1, job.GetProperty("attempt").GetInt32());
        var error = job.GetProperty("error");
        Assert.Equal("csv_field_count", error.GetProperty("code").GetString());
        Assert.Equal(3, error.GetProperty("line").GetInt32());
        Assert.DoesNotContain("private", error.ToString(), StringComparison.Ordinal);
        Assert.Equal(true, await stack.SqlAsync("""
            SELECT routing_key='conversion.failed' AND payload->>'error_code'='csv_field_count'
                AND payload->'rows'='null'::jsonb FROM outbox WHERE job_id=$1 AND exchange='parquet.events'
            """, id));
    }

    [Fact]
    public async Task Conversion()
    {
        using var api = await stack.ClientAsync();
        var id = (await SubmitAsync(api, "id,cost\n1,10\n")).GetProperty("id").GetGuid();
        var job = await WaitAsync(api, id);
        Assert.Equal("SUCCEEDED", job.GetProperty("state").GetString());
        Assert.Equal(1, job.GetProperty("attempt").GetInt32());
        Assert.Equal(1L, job.GetProperty("rows").GetInt64());
        await AdminTests.CheckResultAsync(id);
        await using var stream = await api.GetStreamAsync(job.GetProperty("links").GetProperty("result").GetString(), Token);
        var digest = await SHA256.HashDataAsync(stream, Token);
        Assert.Equal(job.GetProperty("output_sha256").GetString(), System.Convert.ToHexStringLower(digest));
        var events = (string[])(await stack.SqlAsync("SELECT array_agg(type ORDER BY id) FROM job_events WHERE job_id=$1", id))!;
        Assert.Equal(["received", "started", "converted", "succeeded"], events.Take(4));
        var command = (string)(await stack.SqlAsync("SELECT command FROM jobs WHERE id=$1", id))!;
        Assert.Equal(Command.CommandArgs("input", "csv", "output.parquet", "report.json", new(), id.ToString(),
            job.GetProperty("input_sha256").GetString()!, "2048MiB", 2), JsonSerializer.Deserialize<string[]>(command));
        for (int i = 0; ; i++)
        {
            var sent = await stack.SqlAsync("""
                SELECT sent_at IS NOT NULL AND routing_key='conversion.succeeded' AND payload->'rows'='1'::jsonb
                    AND payload->>'job_id'=job_id::text AND headers->>'x-correlation-id'=payload->>'correlation_id'
                FROM outbox WHERE job_id=$1 AND exchange='parquet.events'
                """, id);
            if (sent is true) return;
            Assert.True(i < 40);
            await Task.Delay(250, Token);
        }
    }

    [Fact]
    public async Task MalformedNotificationIsDeadLettered()
    {
        await using var connection = await Messaging.ConnectAsync("test", Token);
        await using var channel = await Messaging.OpenAsync(connection, Token);
        byte[] invalid = "{\"job_id\":42}"u8.ToArray();
        await channel.BasicPublishAsync("", "conversions", invalid, Token);
        for (int i = 0; ; i++)
        {
            var dead = await channel.BasicGetAsync("conversions.dead", true, Token);
            if (dead != null)
            {
                Assert.Equal(invalid, dead.Body.ToArray());
                var reason = Assert.IsType<byte[]>(dead.BasicProperties.Headers!["x-first-death-reason"]);
                Assert.Equal("rejected", Encoding.UTF8.GetString(reason));
                return;
            }
            Assert.True(i < 120);
            await Task.Delay(500, Token);
        }
    }

    [Fact]
    public async Task PublishMatchesPythonBytesAndProperties()
    {
        await using var connection = await Messaging.ConnectAsync("housekeeper", Token);
        await using var channel = await Messaging.OpenAsync(connection, Token);
        string queue = "parquet-net10-" + Guid.NewGuid().ToString("N");
        await channel.QueueDeclareAsync(queue, true, false, false, cancellationToken: Token);
        using var management = new HttpClient(new HttpClientHandler { UseProxy = false });
        management.DefaultRequestHeaders.Authorization = new("Basic",
            System.Convert.ToBase64String("parquet:local-mq-only"u8));
        var jsonb = (string)(await stack.SqlAsync("""
            SELECT jsonb_build_object('client_id', $1::text, 'rows', 2, 'links', jsonb_build_object('self','/a'))::text
            """, "café 😀<>&\u007f\n\""))!;
        const string expected = """{"rows": 2, "links": {"self": "/a"}, "client_id": "caf\u00e9 \ud83d\ude00<>&\u007f\n\""}""";
        HashSet<string> ids = [];
        for (int i = 0; i < 2; i++)
        {
            await Messaging.PublishAsync(channel, new(1, "", queue, jsonb, """{"x-correlation-id":"abc"}""", Guid.NewGuid(), "test"), Token);
            using var response = await management.PostAsJsonAsync(
                new Uri($"http://127.0.0.1:45672/api/queues/%2F/{queue}/get"),
                new { count = 1, ackmode = "ack_requeue_false", encoding = "base64" }, Token);
            response.EnsureSuccessStatusCode();
            var message = Assert.Single((await response.Content.ReadFromJsonAsync<JsonElement[]>(Token))!);
            Assert.Equal(Encoding.ASCII.GetBytes(expected), System.Convert.FromBase64String(message.GetProperty("payload").GetString()!));
            var properties = message.GetProperty("properties");
            string messageId = properties.GetProperty("message_id").GetString()!;
            Assert.Matches("^[0-9a-f]{12}4[0-9a-f]{3}[89ab][0-9a-f]{15}$", messageId);
            Assert.True(ids.Add(messageId));
            Assert.False(properties.TryGetProperty("priority", out _));
            Assert.Equal(2, properties.GetProperty("delivery_mode").GetInt32());
            Assert.Equal("application/json", properties.GetProperty("content_type").GetString());
            Assert.Equal("abc", properties.GetProperty("headers").GetProperty("x-correlation-id").GetString());
        }
        await channel.QueueDeleteAsync(queue, false, false, Token);
    }

    [Fact]
    public async Task MandatoryReturnStaysPending()
    {
        using var api = await stack.ClientAsync();
        var id = (await SubmitAsync(api)).GetProperty("id").GetGuid();
        var row = await stack.SqlAsync("""
            INSERT INTO outbox(job_id, exchange, routing_key, payload, headers)
            SELECT job_id, '', 'unbound', payload, headers FROM outbox WHERE job_id=$1 AND exchange='' RETURNING id
            """, id);
        try
        {
            for (int i = 0; ; i++)
            {
                if (await stack.SqlAsync("""
                    SELECT sent_at IS NULL AND last_error='PublishReturnException' AND available_at>=created_at+interval '5 seconds'
                    FROM outbox WHERE id=$1
                    """, row!) is true) break;
                Assert.True(i < 40);
                await Task.Delay(250, Token);
            }
        }
        // This deliberately unroutable row would otherwise keep the shared outbox pending forever.
        finally { await stack.SqlAsync("DELETE FROM outbox WHERE id=$1", row!); }
    }
}
