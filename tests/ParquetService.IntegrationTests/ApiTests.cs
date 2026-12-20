using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Amazon.S3.Model;
using Npgsql;

namespace ParquetService.IntegrationTests;

[Collection("Before consumers")]
public sealed class ApiTests(Services stack) : IClassFixture<Services>, IAsyncLifetime
{
    private const string Base = "/v1/conversions";
    private const string Csv = "text/csv";
    private const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    private const string Bucket = Services.Bucket;
    private static CancellationToken Token => TestContext.Current.CancellationToken;
    private static HttpClient Client() => new(new HttpClientHandler { UseProxy = false })
    {
        BaseAddress = new Uri("http://127.0.0.1:48000"),
        Timeout = TimeSpan.FromSeconds(30)
    };

    private readonly HttpClient api = Client();
    private string owner = "";
    private string Key => api.DefaultRequestHeaders.GetValues("X-API-Key").Single();

    public async ValueTask InitializeAsync() => owner = await stack.NewClientAsync(api);
    public ValueTask DisposeAsync() { api.Dispose(); return ValueTask.CompletedTask; }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response, int status = 200)
    {
        Assert.Equal(status, (int)response.StatusCode);
        Assert.Equal(status >= 400 ? "application/problem+json" : "application/json", response.Content.Headers.ContentType!.ToString());
        Assert.False(response.Headers.TransferEncodingChunked ?? false);
        var bytes = await response.Content.ReadAsByteArrayAsync(Token);
        Assert.Equal(bytes.Length, response.Content.Headers.ContentLength);
        return JsonElement.Parse(bytes);
    }

    private static async Task<JsonElement> ProblemAsync(HttpResponseMessage response, int status, string code)
    {
        var doc = await JsonAsync(response, status);
        Assert.Equal(status, doc.GetProperty("status").GetInt32());
        Assert.Equal(code, doc.GetProperty("code").GetString());
        Assert.Equal($"https://parquet.example/problems/{code}", doc.GetProperty("type").GetString());
        Assert.Equal(["type", "title", "status", "code", "detail", "hint", "correlation_id"], doc.EnumerateObject().Select(p => p.Name));
        foreach (var field in new[] { "title", "detail", "hint", "correlation_id" })
            Assert.NotEmpty(doc.GetProperty(field).GetString()!);
        Assert.Equal(status == 503 ? TimeSpan.FromSeconds(5) : null, response.Headers.RetryAfter?.Delta);
        if (response.RequestMessage!.Method == HttpMethod.Post) Assert.True(response.Headers.ConnectionClose);
        return doc;
    }

    private Task<HttpResponseMessage> PostAsync(string query = "", string media = Csv, string data = "id\n1\n")
    {
        var body = new ByteArrayContent(Encoding.UTF8.GetBytes(data));
        body.Headers.TryAddWithoutValidation("Content-Type", media);
        return api.PostAsync(Base + query, body, Token);
    }

    private async Task<JsonElement> GetAsync(string path = Base) => await JsonAsync(await api.GetAsync(path, Token));
    private async Task<JsonElement> JobAsync() => await JsonAsync(await PostAsync(), 202);
    private static string Hex(byte[] hash) => System.Convert.ToHexStringLower(hash);

    private sealed class Chunks(int count, bool tail) : HttpContent
    {
        internal string? Digest { get; private set; }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
        {
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            byte[] block = new byte[1 << 20];
            for (int i = 0; i < count; i++)
            {
                Array.Fill(block, (byte)i);
                hash.AppendData(block);
                await stream.WriteAsync(block, Token);
            }
            if (tail)
            {
                hash.AppendData("short tail"u8);
                await stream.WriteAsync("short tail"u8.ToArray(), Token);
            }
            Digest = Hex(hash.GetHashAndReset());
        }
    }

    [Fact]
    public async Task MultipartAndReceipt()
    {
        using var chunks = new Chunks(16, true);
        chunks.Headers.ContentType = new(Csv);
        api.DefaultRequestHeaders.Add("X-Correlation-ID", "batch-1");
        api.DefaultRequestHeaders.Add("traceparent", "00-0123456789abcdef0123456789abcdef-1111222233334444-01");
        api.DefaultRequestHeaders.Add("tracestate", "vendor=abc");
        using var response = await api.PostAsync(Base + "?delimiter=tab&filename=a.csv", chunks, Token);
        var job = await JsonAsync(response, 202);
        var id = job.GetProperty("id").GetGuid();
        Assert.Equal(7, id.Version);
        Assert.Equal(owner, job.GetProperty("client_id").GetString());
        Assert.Equal("QUEUED", job.GetProperty("state").GetString());
        Assert.Equal(0, job.GetProperty("attempt").GetInt32());
        Assert.Equal((16 << 20) + 10, job.GetProperty("input_bytes").GetInt32());
        Assert.Equal(chunks.Digest, job.GetProperty("input_sha256").GetString());
        Assert.Equal("""{"delimiter":"\t"}""", job.GetProperty("options").GetRawText());
        Assert.Equal("a.csv", job.GetProperty("filename").GetString());
        Assert.Equal("batch-1", job.GetProperty("correlation_id").GetString());
        Assert.False(job.TryGetProperty("error", out _));
        Assert.Equal($"{Base}/{id}", response.Headers.Location!.OriginalString);
        Assert.Equal($"{Base}/{id}", job.GetProperty("links").GetProperty("self").GetString());
        Assert.Equal($"{Base}/{id}/result", job.GetProperty("links").GetProperty("result").GetString());
        Assert.True(JsonElement.DeepEquals(job, await GetAsync($"{Base}/{id}")));
        await ProblemAsync(await api.GetAsync($"{Base}/{id}/result", Token), 409, "result_unavailable");
        Assert.Equal($"inputs/{id}", await stack.SqlAsync("SELECT input_key FROM jobs WHERE id=$1", id));
        using var stored = await stack.S3.GetObjectAsync(Bucket, $"inputs/{id}", Token);
        Assert.Equal(chunks.Digest, Hex(await SHA256.HashDataAsync(stored.ResponseStream, Token)));
        Assert.Equal(true, await stack.SqlAsync("""
            SELECT count(*)=1 AND bool_and(exchange='' AND routing_key='conversions' AND sent_at IS NULL
                AND payload=jsonb_build_object('job_id',job_id) AND headers='{"x-correlation-id":"batch-1"}'::jsonb
                AND available_at=created_at) FROM outbox WHERE job_id=$1
            """, id));
        Assert.Equal(true, await stack.SqlAsync("SELECT traceparent IS NULL AND tracestate IS NULL FROM jobs WHERE id=$1", id));
        Assert.Equal(true, await stack.SqlAsync("""
            SELECT count(*)=1 AND bool_and(type='received' AND actor=$2 AND attempt=0) FROM job_events WHERE job_id=$1
            """, id, owner));
        foreach (string sql in new[] { "DELETE FROM job_events WHERE job_id=$1", "UPDATE job_events SET actor='a' WHERE job_id=$1" })
        {
            var error = await Assert.ThrowsAsync<PostgresException>(() => stack.SqlAsync(sql, id));
            Assert.Contains("append-only", error.MessageText, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData("application/json", "json", "application/json")]
    [InlineData("text/csv; charset=utf-8", "csv", "text/csv;charset=utf-8")]
    [InlineData("Text/CSV ; Charset=UTF-8", "csv", "text/csv;Charset=UTF-8")]
    [InlineData(Xlsx, "xlsx", Xlsx)]
    public async Task ContentIsOpaque(string mime, string format, string stored)
    {
        var job = await JsonAsync(await PostAsync("?filename=é😀", mime, "invalid file"), 202);
        Assert.Equal(format, job.GetProperty("format").GetString());
        Assert.Contains("é😀", job.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(stored, await stack.SqlAsync("SELECT content_type FROM jobs WHERE id=$1", job.GetProperty("id").GetGuid()));
    }

    [Fact]
    public async Task EmptyAndAtLimit()
    {
        var job = await JsonAsync(await PostAsync(data: ""), 202);
        Assert.Equal(0, job.GetProperty("input_bytes").GetInt32());
        Assert.Equal(Hex(SHA256.HashData([])), job.GetProperty("input_sha256").GetString());
        using var chunks = new Chunks(17, false);
        chunks.Headers.ContentType = new(Csv);
        var exact = await JsonAsync(await api.PostAsync(Base, chunks, Token), 202);
        Assert.Equal(17 << 20, exact.GetProperty("input_bytes").GetInt32());
    }

    [Fact]
    public async Task LongRequestAndFailedJob()
    {
        string filename = new('a', 9000);
        api.DefaultRequestHeaders.Add("X-Correlation-ID", new string('x', 33000));
        var job = await JsonAsync(await PostAsync("?filename=" + filename), 202);
        Assert.Equal(filename, job.GetProperty("filename").GetString());
        Assert.Equal(7, job.GetProperty("correlation_id").GetGuid().Version);
        var id = job.GetProperty("id").GetGuid();
        await stack.SqlAsync("""
            UPDATE jobs SET state='FAILED',attempt=1,error_code='csv_field_count',
                error_line=3,error_message='Wrong count.',error_hint='Check columns.' WHERE id=$1
            """, id);
        string path = $"{Base}/{id.ToString("D").ToUpperInvariant()}";
        var status = await GetAsync(path);
        Assert.Equal("FAILED", status.GetProperty("state").GetString());
        Assert.Equal(JsonValueKind.Null, status.GetProperty("schema").ValueKind);
        Assert.Equal("""{"code":"csv_field_count","message":"Wrong count.","hint":"Check columns.","line":3,"column":null}""",
            status.GetProperty("error").GetRawText());
        await ProblemAsync(await api.GetAsync(path + "/result", Token), 409, "result_unavailable");
    }

    [Fact]
    public async Task PagesAndGrants()
    {
        var first = await JobAsync();
        var last = await JobAsync();
        var id = last.GetProperty("id").GetGuid();
        var page = await GetAsync(Base + "?limit=2&limit=1&Limit=0");
        Assert.True(JsonElement.DeepEquals(last, Assert.Single(page.GetProperty("items").EnumerateArray())));
        Assert.Equal(id, page.GetProperty("next_cursor").GetGuid());
        var next = await GetAsync($"{Base}?cursor={id}");
        Assert.True(JsonElement.DeepEquals(first, Assert.Single(next.GetProperty("items").EnumerateArray())));
        Assert.Equal(JsonValueKind.Null, next.GetProperty("next_cursor").ValueKind);
        foreach (var query in new[] { "cursor=bad", "limit=0", "limit=101", "cursor=" })
            await ProblemAsync(await api.GetAsync(Base + "?" + query, Token), 400, "invalid_page");
        using var other = Client();
        string reader = await stack.NewClientAsync(other);
        Assert.Empty((await JsonAsync(await other.GetAsync(Base, Token))).GetProperty("items").EnumerateArray());
        foreach (var link in last.GetProperty("links").EnumerateObject())
            await ProblemAsync(await other.GetAsync(link.Value.GetString(), Token), 404, "not_found");
        await stack.SqlAsync("INSERT INTO read_grants VALUES ($1,$2)", reader, owner);
        Assert.True(JsonElement.DeepEquals(last, await JsonAsync(await other.GetAsync($"{Base}/{id:N}", Token))));
        Assert.Equal(2, (await JsonAsync(await other.GetAsync(Base, Token))).GetProperty("items").GetArrayLength());
        string second = await stack.KeyAsync(reader, 2);
        await Assert.ThrowsAsync<PostgresException>(() => stack.KeyAsync(reader, 2));
        await Assert.ThrowsAsync<PostgresException>(() => stack.KeyAsync(reader, 3));
        await stack.SqlAsync("UPDATE api_keys SET revoked_at=now() WHERE client_id=$1 AND slot=1", reader);
        await ProblemAsync(await other.GetAsync(Base, Token), 401, "unauthenticated");
        other.DefaultRequestHeaders.Clear();
        other.DefaultRequestHeaders.Add("X-API-Key", second);
        await JsonAsync(await other.GetAsync(Base, Token));
    }

    private static async Task UntilAsync(Func<Task<bool>> condition)
    {
        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(elapsed.Elapsed < TimeSpan.FromSeconds(10));
            await Task.Delay(50, Token);
        }
    }

    [Fact]
    public async Task NullResultKeyIsAStorageError()
    {
        var id = (await JobAsync()).GetProperty("id").GetGuid();
        await stack.SqlAsync("UPDATE jobs SET state='SUCCEEDED',attempt=1 WHERE id=$1", id);
        await ProblemAsync(await api.GetAsync($"{Base}/{id}/result", Token), 503, "storage_unavailable");
    }

    [Fact]
    public async Task FailedDownloadAuditDoesNotTruncateBufferedBytes()
    {
        using var chunks = new Chunks(8, true);
        chunks.Headers.ContentType = new(Csv);
        var job = await JsonAsync(await api.PostAsync(Base, chunks, Token), 202);
        var id = job.GetProperty("id").GetGuid();
        await stack.SqlAsync("UPDATE jobs SET state='SUCCEEDED',output_key=input_key,output_bytes=input_bytes WHERE id=$1", id);
        await stack.SqlAsync("ALTER TABLE job_events ADD CONSTRAINT reject_download CHECK (type <> 'downloaded') NOT VALID");
        try
        {
            api.DefaultRequestHeaders.Add("X-Correlation-ID", "audit-failure");
            using var response = await api.GetAsync($"{Base}/{id}/result", HttpCompletionOption.ResponseHeadersRead, Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            await using var stream = await response.Content.ReadAsStreamAsync(Token);
            byte[] buffer = new byte[64 << 10];
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            int n;
            while ((n = await stream.ReadAsync(buffer, Token)) > 0)
            {
                hash.AppendData(buffer, 0, n);
                await Task.Delay(5, Token);
            }
            Assert.Equal(chunks.Digest, Hex(hash.GetHashAndReset()));
            Assert.Equal(0L, await stack.SqlAsync("SELECT count(*) FROM job_events WHERE job_id=$1 AND type='downloaded'", id));
        }
        finally { await stack.SqlAsync("ALTER TABLE job_events DROP CONSTRAINT reject_download"); }
    }

    [Fact]
    public async Task ShortStorageStreamAbortsAfterHeaders()
    {
        var id = (await JobAsync()).GetProperty("id").GetGuid();
        await stack.SqlAsync("UPDATE jobs SET state='SUCCEEDED',output_key=input_key,output_bytes=input_bytes+1 WHERE id=$1", id);
        api.DefaultRequestHeaders.Add("X-Correlation-ID", "truncated-result");
        await Assert.ThrowsAnyAsync<HttpRequestException>(() => api.GetAsync($"{Base}/{id}/result", Token));
        Assert.Equal(0L, await stack.SqlAsync("SELECT count(*) FROM job_events WHERE job_id=$1 AND type='downloaded'", id));
    }

    [Fact]
    public async Task Result()
    {
        var job = await JobAsync();
        var id = job.GetProperty("id").GetGuid();
        string key = $"results/{id}/attempt-1.parquet";
        string url = $"{Base}/{id}/result";
        var folder = Directory.CreateTempSubdirectory("parquet-net10-");
        try
        {
            var input = Path.Combine(folder.FullName, "input");
            var output = Path.Combine(folder.FullName, "output.parquet");
            await File.WriteAllTextAsync(input, "id\n1\n", Token);
            Assert.Equal(0, Command.Run(["--input", input, "--format", "csv", "--output", output,
                "--report", Path.Combine(folder.FullName, "report.json")]));
            await using var source = File.OpenRead(output);
            string digest = Hex(await SHA256.HashDataAsync(source, Token));
            source.Position = 0;
            await stack.SqlAsync("""
                UPDATE jobs SET state='SUCCEEDED',output_key=$1,output_bytes=$2,output_sha256=$3,
                attempt=1,rows=1,finished_at=now() WHERE id=$4
                """, key, source.Length, digest, id);
            await ProblemAsync(await api.GetAsync(url, Token), 503, "storage_unavailable");
            Assert.Equal(0L, await stack.SqlAsync("SELECT count(*) FROM job_events WHERE job_id=$1 AND type='downloaded'", id));
            await stack.S3.PutObjectAsync(new PutObjectRequest
            {
                BucketName = Bucket,
                Key = key,
                InputStream = source,
                AutoCloseStream = false,
                UseChunkEncoding = false
            }, Token);
            using var other = Client();
            string reader = await stack.NewClientAsync(other);
            await stack.SqlAsync("INSERT INTO read_grants VALUES ($1,$2)", reader, owner);
            using var response = await other.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, Token);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("application/vnd.apache.parquet", response.Content.Headers.ContentType!.ToString());
            Assert.Equal($"attachment; filename=\"{id}.parquet\"", response.Content.Headers.ContentDisposition!.ToString());
            Assert.Equal(source.Length, response.Content.Headers.ContentLength);
            Assert.Equal(digest, Hex(await SHA256.HashDataAsync(await response.Content.ReadAsStreamAsync(Token), Token)));
            await UntilAsync(async () => await stack.SqlAsync("""
                SELECT count(*) FROM job_events WHERE job_id=$1 AND type='downloaded' AND attempt=1 AND actor=$2
                """, id, reader) is 1L);
            await stack.SqlAsync("UPDATE jobs SET output_deleted_at=now() WHERE id=$1", id);
            await ProblemAsync(await api.GetAsync(url, Token), 410, "result_expired");
        }
        finally { folder.Delete(true); }
    }

    [Theory]
    [InlineData("", "", 401, "unauthenticated")]
    [InlineData("text/plain", "", 415, "unsupported_media_type")]
    [InlineData("application/vnd.ms-excel", "", 415, "unsupported_excel_format")]
    [InlineData("application/vnd.ms-excel.sheet.binary.macroEnabled.12", "", 415, "unsupported_excel_format")]
    [InlineData(Csv, "?types=oops", 400, "invalid_option")]
    [InlineData(Csv, "?columns={\"bad%5Cu0000\":\"VARCHAR\"}", 400, "invalid_option")]
    [InlineData(Csv, "?columns={\"bad%5Cud800\":\"VARCHAR\"}", 400, "invalid_option")]
    [InlineData(Csv, "?sheet=test", 400, "invalid_option")]
    [InlineData(Csv, "?header=true&header=false", 400, "invalid_option")]
    [InlineData(Csv, "?filename=a%00b", 400, "invalid_option")]
    public async Task BadSubmission(string mime, string query, int status, string code)
    {
        api.DefaultRequestHeaders.Add("X-Correlation-ID", "bad-request");
        if (mime == "")
        {
            api.DefaultRequestHeaders.Remove("X-API-Key");
            api.DefaultRequestHeaders.TryAddWithoutValidation("X-API-Key", "");
        }
        var problem = await ProblemAsync(await PostAsync(query, mime), status, code);
        Assert.Equal("bad-request", problem.GetProperty("correlation_id").GetString());
        if (query == "?types=oops")
        {
            Assert.Equal("types must be infer or text.", problem.GetProperty("detail").GetString());
            Assert.Equal("types=text keeps every column.", problem.GetProperty("hint").GetString());
        }
        Assert.Equal(0L, await stack.SqlAsync("SELECT count(*) FROM jobs WHERE client_id=$1", owner));
    }

    private async Task<string[]> OutstandingAsync()
    {
        var result = await stack.S3.ListMultipartUploadsAsync(Bucket, Token);
        return (result.MultipartUploads ?? []).Select(u => u.Key).Order(StringComparer.Ordinal).ToArray();
    }

    [Fact]
    public async Task Disconnect()
    {
        var before = await OutstandingAsync();
        const string cid = "upload-disconnect";
        using (var socket = new TcpClient())
        {
            await socket.ConnectAsync(IPAddress.Loopback, 48000, Token);
            await socket.GetStream().WriteAsync(Encoding.ASCII.GetBytes(
                $"POST {Base} HTTP/1.1\r\nHost: localhost\r\nContent-Length: 10000\r\nX-API-Key: {Key}\r\n" +
                $"X-Correlation-ID: {cid}\r\nContent-Type: text/csv\r\n\r\npartial"), Token);
            await UntilAsync(async () => (await OutstandingAsync()).Except(before).Any());
        }
        await UntilAsync(async () => (await OutstandingAsync()).SequenceEqual(before));
        Assert.Null(await stack.SqlAsync("SELECT id FROM jobs WHERE correlation_id=$1", cid));
    }

    [Theory]
    [InlineData(401, "application/octet-stream", "", "unauthenticated")]
    [InlineData(413, Csv, "", "body_too_large")]
    [InlineData(415, "application/vnd.ms-excel", "", "unsupported_excel_format")]
    [InlineData(400, Csv, "?types=other", "invalid_option")]
    public async Task RejectBeforeBody(int status, string mime, string query, string code)
    {
        if (status == 401) await stack.SqlAsync("UPDATE api_keys SET revoked_at=now() WHERE client_id=$1", owner);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(Token);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, 48000, timeout.Token);
        using var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.Latin1.GetBytes(
            $"POST {Base}{query} HTTP/1.1\r\nHost: localhost\r\nContent-Length: 17825793\r\nX-API-Key: {Key}\r\n" +
            $"Content-Type: {mime}\r\nX-Correlation-ID: é\r\nExpect: 100-continue\r\n\r\n"), timeout.Token);
        using var reader = new StreamReader(stream, Encoding.Latin1);
        string? statusLine = await reader.ReadLineAsync(timeout.Token);
        Assert.StartsWith($"HTTP/1.1 {status} ", statusLine, StringComparison.Ordinal);
        if (status == 413) Assert.Equal("HTTP/1.1 413 Content Too Large", statusLine);
        Dictionary<string, string> headers = new(StringComparer.OrdinalIgnoreCase);
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 } line)
        {
            var pair = line.Split(':', 2);
            headers.Add(pair[0], pair[1].Trim());
        }
        Assert.Equal("close", headers["Connection"]);
        Assert.Equal("application/problem+json", headers["Content-Type"]);
        var chars = new char[int.Parse(headers["Content-Length"], System.Globalization.CultureInfo.InvariantCulture)];
        Assert.Equal(chars.Length, await reader.ReadBlockAsync(chars, timeout.Token));
        var body = JsonElement.Parse(Encoding.Latin1.GetBytes(chars));
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal(7, body.GetProperty("correlation_id").GetGuid().Version);
        Assert.Equal(Encoding.UTF8.GetByteCount(body.GetRawText()).ToString(System.Globalization.CultureInfo.InvariantCulture), headers["Content-Length"]);
    }

    [Fact]
    public async Task StreamedLimit()
    {
        var before = await OutstandingAsync();
        using var chunks = new Chunks(18, false);
        chunks.Headers.ContentType = new(Csv);
        var problem = await ProblemAsync(await api.PostAsync(Base, chunks, Token), 413, "body_too_large");
        Assert.Equal("Content Too Large", problem.GetProperty("title").GetString());
        Assert.Empty((await GetAsync()).GetProperty("items").EnumerateArray());
        var after = await OutstandingAsync();
        Assert.Equal(before, after);
    }

    [Fact]
    public async Task ReceiptFailureRollsBackDispatchAndJob()
    {
        var count = await stack.SqlAsync("SELECT count(*) FROM outbox");
        await stack.SqlAsync("ALTER TABLE job_events ADD CONSTRAINT reject_receipt CHECK (type <> 'received') NOT VALID");
        try
        {
            await ProblemAsync(await PostAsync(), 503, "database_unavailable");
            Assert.Empty((await GetAsync()).GetProperty("items").EnumerateArray());
            Assert.Equal(count, await stack.SqlAsync("SELECT count(*) FROM outbox"));
        }
        finally { await stack.SqlAsync("ALTER TABLE job_events DROP CONSTRAINT reject_receipt"); }
    }

    [Theory]
    [InlineData("GET", 65535, 200)]
    [InlineData("GET", 65536, 414)]
    [InlineData("POST", 65535, 202)]
    [InlineData("POST", 65536, 414)]
    public async Task RequestTargetBoundary(string method, int size, int expected)
    {
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, 48000, Token);
        string target = (Base + "?filename=").PadRight(size, 'f');
        using var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"{method} {target} HTTP/1.1\r\nHost: localhost\r\nContent-Length: 0\r\nX-API-Key: {Key}\r\n" +
            "Content-Type: text/csv\r\nConnection: close\r\n\r\n"), Token);
        using var reader = new StreamReader(stream, Encoding.Latin1);
        Assert.StartsWith($"HTTP/1.1 {expected} ", await reader.ReadLineAsync(Token), StringComparison.Ordinal);
        await reader.ReadToEndAsync(Token);
    }

    [Fact]
    public async Task ManyHeaders()
    {
        for (int i = 0; i < 150; i++) api.DefaultRequestHeaders.Add($"X-H{i}", "test");
        await GetAsync();
    }

    [Fact]
    public async Task RoutesAndHealth()
    {
        using var anon = Client();
        Assert.Equal("ok", (await JsonAsync(await anon.GetAsync("/healthz", Token))).GetString());
        foreach (var path in new[] { Base + "/", "/V1/conversions", Base + "/bad", $"{Base}/{{{Guid.NewGuid()}}}" })
            await ProblemAsync(await anon.GetAsync(path, Token), 404, "not_found");
        using var head = await anon.SendAsync(new HttpRequestMessage(HttpMethod.Head, Base), Token);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, head.StatusCode);
        Assert.Empty(head.Content.Headers.Allow);
        await ProblemAsync(await anon.DeleteAsync(Base, Token), 405, "method_not_allowed");
        await ProblemAsync(await anon.PostAsync("/healthz", null, Token), 405, "method_not_allowed");
        await ProblemAsync(await anon.PostAsync("/unknown", null, Token), 404, "not_found");
        await ProblemAsync(await anon.GetAsync(Base, Token), 401, "unauthenticated");
    }

    [Theory]
    [InlineData("/docs", "swagger-ui")]
    [InlineData("/redoc", "redoc spec-url=\"/openapi.json\"")]
    [InlineData("/docs/oauth2-redirect", "oauth2-redirect")]
    [InlineData("/openapi.json", "health_healthz_get")]
    public async Task DocumentationHeadMatchesGet(string path, string marker)
    {
        using var get = await api.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, Token);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.False(get.Headers.TransferEncodingChunked ?? false);
        Assert.NotNull(get.Content.Headers.ContentLength);
        var bytes = await get.Content.ReadAsByteArrayAsync(Token);
        Assert.Equal(bytes.Length, get.Content.Headers.ContentLength);
        Assert.Contains(marker, Encoding.UTF8.GetString(bytes), StringComparison.Ordinal);
        using var head = await api.SendAsync(new HttpRequestMessage(HttpMethod.Head, path), Token);
        Assert.Equal(get.StatusCode, head.StatusCode);
        Assert.Equal(get.Content.Headers.ContentLength, head.Content.Headers.ContentLength);
        Assert.Equal(get.Content.Headers.ContentType, head.Content.Headers.ContentType);
        Assert.Empty(await head.Content.ReadAsByteArrayAsync(Token));
    }

    [Fact]
    public async Task IntegrationGuide()
    {
        using var anon = Client();
        using var docs = await anon.GetAsync("/docs", Token);
        Assert.Equal(HttpStatusCode.OK, docs.StatusCode);
        Assert.Contains("swagger-ui", await docs.Content.ReadAsStringAsync(Token), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("/openapi.json", await anon.GetStringAsync("/docs/index.js", Token), StringComparison.Ordinal);
        var schema = await JsonAsync(await anon.GetAsync("/openapi.json", Token));
        Assert.Equal("3.1.0", schema.GetProperty("openapi").GetString());
        Assert.Equal("X-API-Key", schema.GetProperty("components").GetProperty("securitySchemes").GetProperty("APIKeyHeader").GetProperty("name").GetString());
        var paths = schema.GetProperty("paths");
        Assert.Equal(4, paths.EnumerateObject().Count());
        foreach (var path in new[] { Base, Base + "/{job_id}", Base + "/{job_id}/result" })
            foreach (var method in paths.GetProperty(path).EnumerateObject())
            {
                var entry = Assert.Single(method.Value.GetProperty("security").EnumerateArray());
                Assert.Empty(entry.GetProperty("APIKeyHeader").EnumerateArray());
                Assert.True(method.Value.GetProperty("responses").GetProperty("401").GetProperty("content").TryGetProperty("application/problem+json", out _));
            }
        Assert.False(schema.TryGetProperty("tags", out _));
        Assert.Contains("X-Correlation-ID", schema.GetProperty("info").GetProperty("description").GetString(), StringComparison.Ordinal);
        var schemas = schema.GetProperty("components").GetProperty("schemas");
        Assert.True(schemas.TryGetProperty("HTTPValidationError", out _));
        Assert.True(schemas.TryGetProperty("ValidationError", out _));
        foreach (var (path, method, summary, operationId) in new[]
        {
            ("/healthz", "get", "Health", "health_healthz_get"),
            (Base, "post", "Submit", "submit_v1_conversions_post"),
            (Base, "get", "History", "history_v1_conversions_get"),
            (Base + "/{job_id}", "get", "Status", "status_v1_conversions__job_id__get"),
            (Base + "/{job_id}/result", "get", "Result", "result_v1_conversions__job_id__result_get")
        })
        {
            var operation = paths.GetProperty(path).GetProperty(method);
            Assert.False(operation.TryGetProperty("tags", out _));
            Assert.Equal(operationId, operation.GetProperty("operationId").GetString());
            Assert.Equal(summary, operation.GetProperty("summary").GetString());
            if (path != "/healthz") Assert.True(operation.GetProperty("responses").TryGetProperty("429", out _));
        }
        var post = paths.GetProperty(Base).GetProperty("post");
        Assert.Contains(post.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "Idempotency-Key");
        Assert.Contains(post.GetProperty("parameters").EnumerateArray(), p => p.GetProperty("name").GetString() == "Expect");
        var content = post.GetProperty("requestBody").GetProperty("content");
        Assert.Equal(3, content.EnumerateObject().Count());
        foreach (var media in new[] { Csv, Xlsx }) Assert.Equal("binary", content.GetProperty(media).GetProperty("schema").GetProperty("format").GetString());
        var wrapper = content.GetProperty("application/json").GetProperty("schema");
        Assert.Equal(["data", "encoding"], wrapper.GetProperty("required").EnumerateArray().Select(x => x.GetString()).Order(StringComparer.Ordinal));
        Assert.Equal(["text", "base64"], wrapper.GetProperty("properties").GetProperty("encoding").GetProperty("enum").EnumerateArray().Select(x => x.GetString()));
    }
}
