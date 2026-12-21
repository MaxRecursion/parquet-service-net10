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
        var held = Enumerable.Range(0, 8).Select(_ => new TcpClient()).ToArray();
        try
        {
            foreach (var socket in held)
            {
                await SendHeadersAsync(socket, 8);
                await ReadResponseAsync(socket, 100);
            }
            var balance = await BalanceAsync("submit");
            Assert.NotNull(balance);
            await FirstResponseAsync(503, "uploads_busy");
            await ProblemAsync(await PostAsync(), 503, "uploads_busy");
            Assert.Equal(balance, await BalanceAsync("submit"));
        }
        finally { foreach (var socket in held) socket.Dispose(); }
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
