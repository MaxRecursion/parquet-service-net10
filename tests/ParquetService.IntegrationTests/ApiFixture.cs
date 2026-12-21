using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace ParquetService.IntegrationTests;

public abstract class ApiFixture(Services services) : IClassFixture<Services>, IAsyncLifetime
{
    protected Services stack { get; } = services;
    protected const string Base = "/v1/conversions";
    protected const string Csv = "text/csv";
    protected const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    protected const string Bucket = Services.Bucket;
    protected static CancellationToken Token => TestContext.Current.CancellationToken;
    protected static HttpClient Client() => new(new HttpClientHandler { UseProxy = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:48000"),
        Timeout = TimeSpan.FromSeconds(30)
    };

    protected HttpClient api { get; } = Client();
    protected string owner { get; private set; } = "";
    protected string Key => api.DefaultRequestHeaders.GetValues("X-API-Key").Single();

    public async ValueTask InitializeAsync() => owner = await stack.NewClientAsync(api);
    public ValueTask DisposeAsync() { api.Dispose(); GC.SuppressFinalize(this); return ValueTask.CompletedTask; }

    protected static async Task<JsonElement> JsonAsync(HttpResponseMessage response, int status = 200)
    {
        // On a wrong status, show the body: a problem's code says which check answered.
        if ((int)response.StatusCode != status)
            Assert.Fail($"Expected {status}, got {(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Token)}");
        Assert.Equal(status >= 400 ? "application/problem+json" : "application/json", response.Content.Headers.ContentType!.ToString());
        Assert.False(response.Headers.TransferEncodingChunked ?? false);
        var bytes = await response.Content.ReadAsByteArrayAsync(Token);
        Assert.Equal(bytes.Length, response.Content.Headers.ContentLength);
        return JsonElement.Parse(bytes);
    }

    protected static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, int status, string code)
    {
        var doc = await JsonAsync(response, status);
        Assert.Equal(status, doc.GetProperty("status").GetInt32());
        Assert.Equal(code, doc.GetProperty("code").GetString());
        Assert.Equal($"https://parquet.example/problems/{code}", doc.GetProperty("type").GetString());
        Assert.Equal(["type", "title", "status", "code", "detail", "hint", "correlation_id"], doc.EnumerateObject().Select(p => p.Name));
        foreach (var field in new[] { "title", "detail", "hint", "correlation_id" })
            Assert.NotEmpty(doc.GetProperty(field).GetString()!);
        if (code == "rate_limited") Assert.InRange(response.Headers.RetryAfter!.Delta!.Value.TotalSeconds, 1, 60);
        else Assert.Equal(status is 429 or 503 ? TimeSpan.FromSeconds(5) : null, response.Headers.RetryAfter?.Delta);
        if (response.RequestMessage!.Method == HttpMethod.Post) Assert.True(response.Headers.ConnectionClose);
        return doc;
    }

    protected Task<HttpResponseMessage> PostAsync(string query = "", string media = Csv, string data = "id\n1\n")
    {
        var body = new ByteArrayContent(Encoding.UTF8.GetBytes(data));
        body.Headers.TryAddWithoutValidation("Content-Type", media);
        return api.PostAsync(Base + query, body, Token);
    }

    protected async Task<JsonElement> GetAsync(string path = Base) => await JsonAsync(await api.GetAsync(path, Token));
    protected async Task<JsonElement> JobAsync() => await JsonAsync(await PostAsync(), 202);

    protected async Task<string> FillCapacityAsync()
    {
        string other = Guid.NewGuid().ToString();
        await stack.SqlAsync("INSERT INTO clients (id,name) VALUES ($1,'load')", other);
        await stack.SqlAsync("""
            INSERT INTO jobs (id,client_id,state,format,options,correlation_id,input_key,input_bytes,input_sha256)
            SELECT uuidv7(),$1,'QUEUED','csv','{}','test','placeholder',1,'test' FROM generate_series(1,200)
            """, other);
        return other;
    }

    protected async Task<string[]> InputsAsync()
    {
        var listing = await stack.S3.ListObjectsV2Async(new() { BucketName = Bucket, Prefix = "inputs/" }, Token);
        return (listing.S3Objects ?? []).Select(o => o.Key).Order(StringComparer.Ordinal).ToArray();
    }

    protected async Task SendHeadersAsync(TcpClient socket, int size, string query = "", string media = Csv,
        string extra = "", string method = "POST")
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        await socket.ConnectAsync(IPAddress.Loopback, 48000, timeout.Token);
        await socket.GetStream().WriteAsync(Encoding.Latin1.GetBytes(
            $"{method} {Base}{query} HTTP/1.1\r\nHost: localhost\r\nContent-Length: {size}\r\nX-API-Key: {Key}\r\n" +
            $"Content-Type: {media}\r\nX-Correlation-ID: é\r\nExpect: 100-continue\r\n{extra}\r\n"), timeout.Token);
    }

    protected async Task<JsonElement> FirstResponseAsync(int status, string? code = null, int size = 16 << 20,
        string query = "", string media = Csv, string extra = "", string method = "POST")
    {
        using var socket = new TcpClient();
        await SendHeadersAsync(socket, size, query, media, extra, method);
        var (body, replayed) = await ReadResponseAsync(socket, status, code, method);
        Assert.Equal(status == 202, replayed);
        return body;
    }

    protected static async Task<(JsonElement Body, bool Replayed)> ReadResponseAsync(TcpClient socket, int status,
        string? code = null, string method = "POST")
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        // Latin-1 keeps one char per byte for Content-Length. Decode the body below as UTF-8.
        using var reader = new StreamReader(socket.GetStream(), Encoding.Latin1, leaveOpen: true);
        string? statusLine = await reader.ReadLineAsync(timeout.Token);
        if (status != 100) Assert.False(statusLine?.StartsWith("HTTP/1.1 100 ", StringComparison.Ordinal));
        Assert.StartsWith($"HTTP/1.1 {status} ", statusLine, StringComparison.Ordinal);
        if (status == 413) Assert.Equal("HTTP/1.1 413 Content Too Large", statusLine);
        if (status == 422) Assert.Equal("HTTP/1.1 422 Unprocessable Content", statusLine);
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
        {
            var pair = line.Split(':', 2);
            headers.Add(pair[0], pair[1].Trim());
        }
        if (status == 100) return (default, false);
        if (code == "rate_limited") Assert.InRange(int.Parse(headers["Retry-After"], CultureInfo.InvariantCulture), 1, 60);
        else if (status is 429 or 503) Assert.Equal("5", headers["Retry-After"]);
        else Assert.False(headers.ContainsKey("Retry-After"));
        var chars = new char[int.Parse(headers["Content-Length"], CultureInfo.InvariantCulture)];
        Assert.Equal(chars.Length, await reader.ReadBlockAsync(chars, timeout.Token));
        var body = JsonElement.Parse(Encoding.Latin1.GetBytes(chars));
        Assert.Equal(Encoding.UTF8.GetByteCount(body.GetRawText()), chars.Length);
        bool replayed = headers.TryGetValue("Idempotent-Replayed", out string? flag);
        if (replayed) Assert.Equal("true", flag);
        if (method == "POST" && (status != 202 || replayed)) Assert.Equal("close", headers["Connection"]);
        if (status == 202)
            Assert.Equal(body.GetProperty("links").GetProperty("self").GetString(), headers["Location"]);
        else
        {
            Assert.Equal("application/problem+json", headers["Content-Type"]);
            Assert.Equal(code, body.GetProperty("code").GetString());
            Assert.NotEmpty(body.GetProperty("detail").GetString()!);
            Assert.NotEmpty(body.GetProperty("hint").GetString()!);
            Assert.Equal(7, body.GetProperty("correlation_id").GetGuid().Version);
        }
        return (body, replayed);
    }
}
