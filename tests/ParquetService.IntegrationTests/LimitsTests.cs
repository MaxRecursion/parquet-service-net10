using System.Net.Sockets;

namespace ParquetService.IntegrationTests;

[Collection("Before consumers")]
public sealed class LimitsTests(Services services) : ApiFixture(services)
{
    [Theory]
    [InlineData(401, "application/octet-stream", "", "unauthenticated")]
    [InlineData(413, Csv, "", "body_too_large")]
    [InlineData(415, "application/vnd.ms-excel", "", "unsupported_excel_format")]
    [InlineData(400, Csv, "?types=other", "invalid_option")]
    public async Task RejectBeforeBody(int status, string mime, string query, string code)
    {
        if (status == 401) await stack.SqlAsync("UPDATE api_keys SET revoked_at=now() WHERE client_id=$1", owner);
        await FirstResponseAsync(status, code, 17825793, query, mime);
    }

    [Fact]
    public async Task BucketAndUnfinished()
    {
        await stack.SqlAsync("UPDATE clients SET submissions_per_minute=1,reads_per_minute=1,max_unfinished_jobs=1 WHERE id=$1", owner);
        await JobAsync();
        var submit = await BalanceAsync("submit");
        Assert.NotNull(submit);
        await FirstResponseAsync(429, "too_many_unfinished_jobs");
        await ProblemAsync(await PostAsync(), 429, "too_many_unfinished_jobs");
        await stack.SqlAsync("UPDATE clients SET max_unfinished_jobs=2 WHERE id=$1", owner);
        await FirstResponseAsync(429, "rate_limited");
        await GetAsync();
        var read = await BalanceAsync("read");
        Assert.NotNull(read);
        await FirstResponseAsync(429, "rate_limited", method: "GET");
        await ProblemAsync(await PostAsync(), 429, "rate_limited");
        await ProblemAsync(await api.GetAsync(Base, Token), 429, "rate_limited");
        Assert.Equal(submit, await BalanceAsync("submit"));
        Assert.Equal(read, await BalanceAsync("read"));
    }

    [Fact]
    public async Task AuthenticatedErrorsShareTheReadBudget()
    {
        await stack.SqlAsync("UPDATE clients SET reads_per_minute=2 WHERE id=$1", owner);
        await ProblemAsync(await api.GetAsync(Base + "?limit=0", Token), 400, "invalid_page");
        string path = $"{Base}/{Guid.NewGuid()}";
        await ProblemAsync(await api.GetAsync(path, Token), 404, "not_found");
        await ProblemAsync(await api.GetAsync(path + "/result", Token), 429, "rate_limited");
    }

    private Task<object?> BalanceAsync(string bucket) => stack.SqlAsync(
        "SELECT row(tokens,refilled_at)::text FROM rate_buckets WHERE client_id=$1 AND bucket=$2", owner, bucket);

    [Fact]
    public async Task Slots()
    {
        await stack.SqlAsync("UPDATE clients SET submissions_per_minute=8 WHERE id=$1", owner);
        List<TcpClient> held = [];
        try
        {
            while (held.Count < 8) held.Add(await HoldSlotAsync());
            var balance = await BalanceAsync("submit");
            Assert.NotNull(balance);
            await FirstResponseAsync(503, "uploads_busy");
            await ProblemAsync(await PostAsync(), 503, "uploads_busy");
            Assert.Equal(balance, await BalanceAsync("submit"));
            // Finish the held uploads instead of hanging up. The API frees a slot before it
            // answers 202, but after a hang-up only once its S3 abort returns, which the next
            // test could overtake.
            foreach (var socket in held)
            {
                await socket.GetStream().WriteAsync("id\n1234\n"u8.ToArray(), Token);
                await ReadResponseAsync(socket, 202);
            }
        }
        finally { foreach (var socket in held) socket.Dispose(); }
    }

    // An upload an earlier test abandoned keeps its slot until its S3 abort returns, so retry briefly.
    private async Task<TcpClient> HoldSlotAsync()
    {
        for (int attempt = 1; ; attempt++)
        {
            var socket = new TcpClient();
            await SendHeadersAsync(socket, 8);
            var head = new byte[12];
            await socket.GetStream().ReadExactlyAsync(head, Token);
            string status = System.Text.Encoding.ASCII.GetString(head);
            if (status == "HTTP/1.1 100")
            {
                await socket.GetStream().ReadExactlyAsync(new byte[13], Token); // " Continue\r\n\r\n"
                return socket;
            }
            socket.Dispose();
            Assert.Equal("HTTP/1.1 503", status);
            Assert.True(attempt < 50, "An upload slot stayed busy for 5 s.");
            await Task.Delay(100, Token);
        }
    }

    [Fact]
    public async Task TotalCapacity()
    {
        string other = await FillCapacityAsync();
        try
        {
            await FirstResponseAsync(503, "service_busy");
            await ProblemAsync(await PostAsync(), 503, "service_busy");
        }
        finally { await stack.SqlAsync("DELETE FROM jobs WHERE client_id=$1", other); }
    }
}
