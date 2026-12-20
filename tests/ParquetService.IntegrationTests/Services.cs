using System.Diagnostics;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.S3;
using Npgsql;

namespace ParquetService.IntegrationTests;

public sealed class Services : IAsyncLifetime
{
    internal const string Bucket = "conversions";
    internal Db DbSource { get; }
    internal AmazonS3Client S3 { get; }

    internal static string Project => Db.Required("COMPOSE_PROJECT_NAME");

    internal static async Task<string> RunAsync(params string[] args)
    {
        Assert.StartsWith("parquet-net10-test-", Project, StringComparison.Ordinal);
        var start = new ProcessStartInfo(args[0])
        {
            RedirectStandardOutput = true,
            WorkingDirectory = Db.Required("PROOF_ROOT")
        };
        foreach (var arg in args.Skip(1)) start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        string result = await process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        await process.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, process.ExitCode);
        return result.Trim();
    }

    internal static Task<string> ComposeAsync(params string[] args) =>
        RunAsync([.. Db.Required("COMPOSE").Split(' '), "-p", Project, .. args]);

    public Services()
    {
        if (!Db.Required("COMPOSE_PROJECT_NAME").StartsWith("parquet-net10-test-", StringComparison.Ordinal) ||
            Db.Required("DATABASE_URL") != "postgresql://parquet:local-db-only@127.0.0.1:45432/parquet" ||
            Db.Required("S3_ENDPOINT") != "http://127.0.0.1:48333")
            throw new InvalidOperationException("Use make integration with the isolated Compose stack.");
        DbSource = Db.Open();
        S3 = Storage.Open(Db.Required("S3_ENDPOINT"));
    }

    public async ValueTask InitializeAsync()
    {
        for (int i = 0; ; i++)
        {
            try { await S3.GetBucketLocationAsync(Bucket, TestContext.Current.CancellationToken); return; }
            catch (AmazonS3Exception) when (i < 19) { await Task.Delay(1000, TestContext.Current.CancellationToken); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        S3.Dispose();
        await DbSource.DisposeAsync();
    }

    internal async Task<object?> SqlAsync(string sql, params object[] parameters)
    {
        await using var conn = await DbSource.OpenConnectionAsync(TestContext.Current.CancellationToken);
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (object value in parameters) cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        return await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    internal async Task<HttpClient> ClientAsync()
    {
        var http = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri("http://127.0.0.1:48000/v1/conversions/"),
            Timeout = TimeSpan.FromSeconds(300)
        };
        await NewClientAsync(http);
        return http;
    }

    internal static async Task<JsonElement> SubmitAsync(HttpClient api, string csv = "id\n1\n")
    {
        using var body = new StringContent(csv, Encoding.UTF8, "text/csv");
        using var response = await api.PostAsync("/v1/conversions", body, TestContext.Current.CancellationToken);
        Assert.Equal(System.Net.HttpStatusCode.Accepted, response.StatusCode);
        var job = await response.Content.ReadFromJsonAsync<JsonElement>(TestContext.Current.CancellationToken);
        Assert.Equal(job.GetProperty("links").GetProperty("self").GetString(), response.Headers.Location!.ToString());
        return job;
    }

    internal static async Task<JsonElement> WaitAsync(HttpClient api, Guid id, int seconds = 60, bool running = false)
    {
        var token = TestContext.Current.CancellationToken;
        var start = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            var job = await api.GetFromJsonAsync<JsonElement>(id.ToString(), token);
            var state = job.GetProperty("state").GetString();
            if (running ? state == "RUNNING" : state is "SUCCEEDED" or "FAILED") return job;
            Assert.True(start.Elapsed.TotalSeconds < seconds, $"Job {id} in {state}");
            await Task.Delay(500, token);
        }
    }

    internal async Task<string> NewClientAsync(HttpClient http)
    {
        string id = Guid.CreateVersion7().ToString();
        await SqlAsync("INSERT INTO clients (id,name) VALUES ($1,'test')", id);
        string key = await KeyAsync(id, 1);
        http.DefaultRequestHeaders.Add("X-API-Key", key);
        return id;
    }

    internal async Task<string> KeyAsync(string id, int slot)
    {
        string key = System.Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await SqlAsync("INSERT INTO api_keys (id,client_id,key_hash,slot) VALUES ($1,$2,$3,$4)",
            Guid.NewGuid().ToString(), id, SHA256.HashData(Encoding.UTF8.GetBytes(key)), slot);
        return key;
    }
}
