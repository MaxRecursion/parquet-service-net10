using System.Diagnostics;
using System.Globalization;
using System.Net.Http.Json;
using System.Text.Json;
using static ParquetService.IntegrationTests.Services;

namespace ParquetService.IntegrationTests;

// Only the proof scripts select these tests. Each gets its own disposable project.
public sealed partial class ProofTests(Services stack, ITestOutputHelper output) : IClassFixture<Services>
{
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static void Success(JsonElement job, int rows, int attempt = 1)
    {
        Assert.Equal("SUCCEEDED", job.GetProperty("state").GetString());
        Assert.Equal(attempt, job.GetProperty("attempt").GetInt32());
        Assert.Equal(rows, job.GetProperty("rows").GetInt32());
    }

    [Fact(Explicit = true)]
    public async Task RabbitLoss()
    {
        using var api = await stack.ClientAsync();
        await ComposeAsync("stop", "worker");
        var first = (await SubmitAsync(api)).GetProperty("id").GetGuid();
        const string sent = "SELECT sent_at IS NOT NULL FROM outbox WHERE job_id=$1";
        for (int i = 0; await stack.SqlAsync(sent, first) is not true; i++)
        {
            Assert.True(i < 60);
            await Task.Delay(500, Token);
        }
        await ComposeAsync("stop", "rabbitmq");
        var job = await SubmitAsync(api, "id\n2\n");
        var second = job.GetProperty("id").GetGuid();
        Assert.Equal("QUEUED", job.GetProperty("state").GetString());
        Assert.Equal(false, await stack.SqlAsync(sent, second));
        await ComposeAsync("rm", "-f", "rabbitmq");
        await RunAsync("docker", "volume", "rm", Project + "_rabbitdata");
        await ComposeAsync("up", "-d", "--no-build", "--wait", "rabbitmq");
        await ComposeAsync("start", "worker");
        foreach (var id in new[] { second, first }) Success(await WaitAsync(api, id, 150), 1);
        Assert.Equal(true, await stack.SqlAsync("""
            SELECT count(*)>=2 AND bool_and(sent_at IS NOT NULL) FROM outbox WHERE job_id=$1 AND exchange=''
            """, first));
    }

    private static int CsvRows => int.Parse(Db.Required("CSV_MIB"), CultureInfo.InvariantCulture) * 1024 - 1;

    private static async Task<Guid> UploadAsync(HttpClient api, string format)
    {
        string file = Path.Join(Db.Required("PROOF_DATA"), "large." + format);
        await using var input = File.OpenRead(file);
        using var content = new StreamContent(input);
        content.Headers.ContentType = new(format switch
        {
            "csv" => "text/csv",
            "xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            _ => "application/json"
        });
        using var response = await api.PostAsync("/v1/conversions", content, Token);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        var job = await response.Content.ReadFromJsonAsync<JsonElement>(Token);
        Assert.Equal(input.Length, job.GetProperty("input_bytes").GetInt64());
        File.Delete(file);
        return job.GetProperty("id").GetGuid();
    }

    [Fact(Explicit = true)]
    public async Task KillWorker()
    {
        using var api = await stack.ClientAsync();
        var id = await UploadAsync(api, "csv");
        await WaitAsync(api, id, running: true);
        // Match the first two argv entries, so this probe cannot match itself.
        const string probe = """
            for f in /proc/[0-9]*/cmdline; do
                [ "$(tr '\000' ' ' <"$f" | cut -d' ' -f1-2)" = 'parquet-service convert' ] && echo found
            done
            exit 0
            """;
        var timer = Stopwatch.StartNew();
        while (await ComposeAsync("exec", "-T", "worker", "sh", "-c", probe) != "found")
            Assert.True(timer.Elapsed.TotalSeconds < 30);
        await ComposeAsync("kill", "-s", "SIGKILL", "worker");
        await ComposeAsync("start", "worker");
        var job = await WaitAsync(api, id, 300);
        Success(job, CsvRows, 2);
        Assert.Equal($"/v1/conversions/{id}", job.GetProperty("links").GetProperty("self").GetString());
        var events = (string[])(await stack.SqlAsync("SELECT array_agg(type ORDER BY id) FROM job_events WHERE job_id=$1", id))!;
        Assert.Equal(["received", "started", "requeued", "started", "converted", "succeeded"], events);
        var results = await stack.S3.ListObjectsV2Async(new() { BucketName = Bucket, Prefix = $"results/{id}/" }, Token);
        Assert.Equal($"results/{id}/attempt-2.parquet", Assert.Single(results.S3Objects).Key);
    }

    private static async Task<long> PeakAsync(string service) =>
        long.Parse(await ComposeAsync("exec", "-T", service, "cat", "/sys/fs/cgroup/memory.peak"), CultureInfo.InvariantCulture);

    [Fact(Explicit = true)]
    public async Task Large()
    {
        using var api = await stack.ClientAsync();
        int xlsxRows = int.Parse(Db.Required("XLSX_ROWS"), CultureInfo.InvariantCulture);
        foreach (var (format, rows) in new[] { ("csv", CsvRows), ("json", CsvRows), ("xlsx", xlsxRows) })
        {
            var timer = Stopwatch.StartNew();
            var id = await UploadAsync(api, format);
            double uploaded = timer.Elapsed.TotalSeconds;
            var job = await WaitAsync(api, id, 1550);
            double elapsed = timer.Elapsed.TotalSeconds;
            long apiPeak = await PeakAsync("api");
            long workerPeak = await PeakAsync("worker");
            string line = $"{format} {job.GetProperty("input_bytes")} {job.GetProperty("rows")} {job.GetProperty("output_bytes")} " +
                $"{uploaded:F2} {elapsed:F2} {apiPeak} {workerPeak}\n";
            output.WriteLine(line);
            await File.AppendAllTextAsync(Path.Join(Db.Required("PROOF_DATA"), "results"), line, Token);
            Success(job, rows);
            Assert.True(apiPeak < 300_000_000);
        }
    }
}
