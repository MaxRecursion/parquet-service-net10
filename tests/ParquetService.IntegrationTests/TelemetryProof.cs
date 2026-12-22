using System.Net.Http.Json;
using System.Text.Json;
using static ParquetService.IntegrationTests.Services;

namespace ParquetService.IntegrationTests;

public sealed partial class ProofTests
{
    private const string Trace = "0123456789abcdef0123456789abcdef";
    private const string Proxy = "datasources/proxy/uid/";
    private const string Prometheus = Proxy + "prometheus/api/v1/";

    [Fact(Explicit = true)]
    public async Task Telemetry()
    {
        using var grafana = new HttpClient(new HttpClientHandler { UseProxy = false })
        {
            BaseAddress = new Uri($"http://127.0.0.1:{Db.Required("GRAFANA_PORT")}/api/")
        };
        grafana.DefaultRequestHeaders.Authorization = new("Basic", "YWRtaW46YWRtaW4=");
        grafana.DefaultRequestHeaders.Accept.Add(new("application/json"));
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var token = timeout.Token;
        while (true)
        {
            try
            {
                using var health = await grafana.GetAsync("health", token);
                if (health.IsSuccessStatusCode) break;
            }
            catch (HttpRequestException) { }
            await Task.Delay(1000, token);
        }

        using var api = await stack.ClientAsync();
        api.DefaultRequestHeaders.Add("X-Correlation-ID", "proof");
        api.DefaultRequestHeaders.Add("tracestate", "vendor=proof");
        api.DefaultRequestHeaders.Add("traceparent", $"00-{Trace}-0000000000000001-01");
        const string cell = "private-cell-7901";
        var id = (await SubmitAsync(api, $"name\n{cell}\n")).GetProperty("id").GetGuid();
        foreach (string name in new[] { "X-Correlation-ID", "tracestate", "traceparent" })
            api.DefaultRequestHeaders.Remove(name);
        var job = await WaitAsync(api, id);
        Success(job, 1);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        var headers = JsonElement.Parse((string)(await stack.SqlAsync(
            "SELECT headers FROM outbox WHERE job_id=$1 AND exchange='parquet.events'", id))!);
        Assert.Equal("vendor=proof", headers.GetProperty("tracestate").GetString());
        Assert.Equal("proof", headers.GetProperty("x-correlation-id").GetString());
        var completion = headers.GetProperty("traceparent").GetString()!.Split('-');
        Assert.Equal(Trace, completion[1]);
        var receipt = (string)(await stack.SqlAsync("SELECT traceparent FROM jobs WHERE id=$1", id))!;
        string server = receipt.Split('-')[2], worker = completion[2];

        var broken = (await SubmitAsync(api, "id,cost\n1,10\n2,3,4\n")).GetProperty("id").GetGuid();
        Assert.Equal("FAILED", (await WaitAsync(api, broken)).GetProperty("state").GetString());
        foreach (var service in new[] { "api", "worker" })
        {
            string logs = await ComposeAsync("logs", "--no-log-prefix", service);
            Assert.False(logs.Contains(cell, StringComparison.Ordinal) ||
                logs.Contains(api.DefaultRequestHeaders.GetValues("X-API-Key").Single(), StringComparison.Ordinal), "Sensitive log data");
            var rows = logs.Split('\n').Select(line => JsonElement.Parse(line)).ToArray();
            var row = rows.First(r => r.GetProperty("job_id").GetString() == id.ToString() &&
                r.GetProperty("trace_id").GetString() == Trace);
            Assert.Equal(job.GetProperty("client_id").GetString(), row.GetProperty("client_id").GetString());
            Assert.Equal("proof", row.GetProperty("correlation_id").GetString());
            Assert.Equal(service == "api" ? server : worker, row.GetProperty("span_id").GetString());
            output.WriteLine(row.ToString());
        }

        Task<JsonElement> GetAsync(string path) => grafana.GetFromJsonAsync<JsonElement>(path, token);
        var dashboard = (await GetAsync("dashboards/uid/parquet")).GetProperty("dashboard");
        Assert.Equal("parquet", dashboard.GetProperty("uid").GetString());
        Assert.Equal("Parquet conversions", dashboard.GetProperty("title").GetString());
        var rules = await GetAsync("v1/provisioning/alert-rules");
        Assert.Equal(["parquet-dead", "parquet-failures", "parquet-outbox", "parquet-queue"],
            rules.EnumerateArray().Select(r => r.GetProperty("uid").GetString()).Order(StringComparer.Ordinal));

        while (true)
        {
            using var response = await grafana.GetAsync(Proxy + "tempo/api/traces/" + Trace, token);
            if (response.IsSuccessStatusCode && CheckChain(await response.Content.ReadFromJsonAsync<JsonElement>(token), server, worker))
                break;
            await Task.Delay(2000, token);
        }
        foreach (var metric in new[] { "queue_wait_seconds_count", "conversion_seconds_count", "outbox_oldest_unsent_seconds" })
        {
            while ((await GetAsync(Prometheus + "query?query=parquet_" + metric)).GetProperty("data").GetProperty("result").GetArrayLength() == 0)
                await Task.Delay(2000, token);
        }
        string[] expected = [
            "parquet_queue_wait_seconds_bucket", "parquet_queue_wait_seconds_count", "parquet_queue_wait_seconds_sum",
            "parquet_conversion_seconds_bucket", "parquet_conversion_seconds_count", "parquet_conversion_seconds_sum",
            "parquet_input_bytes_bucket", "parquet_input_bytes_count", "parquet_input_bytes_sum", "parquet_failures_total",
            "parquet_jobs", "parquet_dead_letters", "parquet_oldest_queued_job_seconds", "parquet_outbox_oldest_unsent_seconds"
        ];
        while (true)
        {
            var names = (await GetAsync(Prometheus + "label/__name__/values")).GetProperty("data")
                .EnumerateArray().Select(n => n.GetString()!).ToHashSet(StringComparer.Ordinal);
            if (names.IsSupersetOf(expected))
            {
                Assert.DoesNotContain(names, n => n.StartsWith("dotnet_", StringComparison.Ordinal) ||
                    n.StartsWith("process_", StringComparison.Ordinal) || n.StartsWith("http_server_request_duration_seconds", StringComparison.Ordinal));
                var parquet = names.Where(n => n.StartsWith("parquet_", StringComparison.Ordinal));
                Assert.Equal(expected.Order(StringComparer.Ordinal), parquet.Order(StringComparer.Ordinal));
                break;
            }
            await Task.Delay(2000, token);
        }
        string query = Uri.EscapeDataString("{service_name=~\"api|worker\"} | trace_id = \"" + Trace + "\"");
        while (true)
        {
            var streams = (await GetAsync(Proxy + "loki/loki/api/v1/query_range?query=" + query)).GetProperty("data").GetProperty("result");
            var services = streams.EnumerateArray().Select(s => s.GetProperty("stream").GetProperty("service_name").GetString()).ToHashSet();
            if (services.SetEquals(["api", "worker"])) break;
            await Task.Delay(2000, token);
        }
    }

    private static bool CheckChain(JsonElement data, string server, string worker)
    {
        static string Hex(JsonElement span, string key) => System.Convert.ToHexStringLower(span.GetProperty(key).GetBytesFromBase64());
        var spans = (from batch in data.GetProperty("batches").EnumerateArray()
                     let service = batch.GetProperty("resource").GetProperty("attributes").EnumerateArray()
                         .Single(a => a.GetProperty("key").GetString() == "service.name").GetProperty("value").GetProperty("stringValue").GetString()
                     from scope in batch.GetProperty("scopeSpans").EnumerateArray()
                     from span in scope.GetProperty("spans").EnumerateArray()
                     select new { Service = service, Name = span.GetProperty("name").GetString(), Id = Hex(span, "spanId"), Parent = Hex(span, "parentSpanId") }).ToArray();
        if (spans.Length < 4) return false;
        Assert.Equal(4, spans.Length);
        var request = Assert.Single(spans, s => s.Name == "POST /v1/conversions");
        Assert.Equal(("api", server, "0000000000000001"), (request.Service, request.Id, request.Parent));
        var dispatch = Assert.Single(spans, s => s.Parent == server);
        Assert.Equal(("housekeeper", "publish"), (dispatch.Service, dispatch.Name));
        var conversion = Assert.Single(spans, s => s.Parent == dispatch.Id);
        Assert.Equal(("worker", "convert", worker), (conversion.Service, conversion.Name, conversion.Id));
        var completion = Assert.Single(spans, s => s.Parent == worker);
        Assert.Equal(("housekeeper", "publish"), (completion.Service, completion.Name));
        return true;
    }
}
