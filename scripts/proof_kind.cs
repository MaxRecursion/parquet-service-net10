#:property PublishAot=false
#:property AssemblyName=ParquetNet10KindProof
#:property RestorePackagesWithLockFile=false
// Run via make kind-proof PROOF=kill|slow|limits|scale|term.
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

const string route = "/v1/conversions";
string directory = Environment.GetEnvironmentVariable("PROOF_DATA") ?? throw new InvalidOperationException("Missing PROOF_DATA.");
if (args is not ["kill" or "term" or "slow" or "scale" or "limits"])
{
    Console.Error.WriteLine("Use PROOF=kill|slow|limits|scale|term.");
    return 1;
}

string client = "proof-" + Guid.NewGuid().ToString("N")[..12];
string key = Admin("create", client);
using var api = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false })
{
    BaseAddress = new Uri("http://127.0.0.1:38080"),
    Timeout = TimeSpan.FromSeconds(300)
};
api.DefaultRequestHeaders.Add("X-API-Key", key);
switch (args[0])
{
    case "kill": await InterruptAsync(true); break;
    case "term": await InterruptAsync(false); break;
    case "slow": await SlowAsync(); break;
    case "scale": await ScaleAsync(); break;
    case "limits": await LimitsAsync(); break;
}
return 0;

static string Kube(params string[] arguments)
{
    var start = new ProcessStartInfo("kubectl")
    {
        RedirectStandardOutput = true,
        ArgumentList = { "--context=kind-parquet-net10", "-n", "parquet" }
    };
    foreach (string arg in arguments) start.ArgumentList.Add(arg);
    using var child = Process.Start(start)!;
    string output = child.StandardOutput.ReadToEnd();
    child.WaitForExit();
    if (child.ExitCode != 0) throw new InvalidOperationException($"kubectl {arguments[0]} exited {child.ExitCode}");
    return output.TrimEnd('\r', '\n');
}

static string Admin(params string[] arguments) =>
    Kube(["exec", "deploy/api", "--", "parquet-service", "admin", .. arguments]);

async Task<string> SubmitAsync(HttpContent csv, Stopwatch? timer = null)
{
    using (csv)
    {
        csv.Headers.ContentType = new("text/csv");
        using var response = await api.PostAsync(route, csv);
        if (timer != null)
        {
            double elapsed = timer.Elapsed.TotalSeconds;
            Console.WriteLine($"{(int)response.StatusCode} {elapsed:F1} seconds");
            if (elapsed <= 90) throw new InvalidOperationException("Upload was too fast.");
        }
        if (response.StatusCode != HttpStatusCode.Accepted)
            throw new InvalidOperationException($"POST returned {(int)response.StatusCode}");
        return response.Headers.Location?.OriginalString ?? throw new InvalidDataException("Missing Location.");
    }
}

async Task<JsonElement> WaitAsync(string url, int attempt)
{
    for (int i = 0; i < 300; i++)
    {
        using var response = await api.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var job = JsonElement.Parse(await response.Content.ReadAsByteArrayAsync());
        string? state = job.GetProperty("state").GetString();
        if (state is "SUCCEEDED" or "FAILED")
        {
            int actual = job.GetProperty("attempt").GetInt32();
            string error = job.TryGetProperty("error", out var value) ? value.GetRawText() : "None";
            Console.WriteLine($"{job.GetProperty("id")} {state} {actual} {error}");
            if (state != "SUCCEEDED" || actual != attempt)
                throw new InvalidOperationException($"Expected success on attempt {attempt}.");
            return job;
        }
        await Task.Delay(2000);
    }
    throw new TimeoutException(url);
}

async Task InterruptAsync(bool force)
{
    string pod = Kube("get", "pod", "-l", "app=worker", "-o", "name");
    if (pod.Length == 0 || pod.Contains('\n')) throw new InvalidOperationException("Expected one worker.");
    string url = await SubmitAsync(new StreamContent(File.OpenRead(Path.Join(directory, "large.csv"))));
    const string probe = """
        for f in /proc/[0-9]*/cmdline; do
            [ "$(tr '\000' ' ' <"$f" | cut -d' ' -f1-2)" = 'parquet-service convert' ] && echo found
        done
        exit 0
        """;
    for (int i = 0; ; i++)
    {
        if (i == 60) throw new TimeoutException("No converter.");
        if (Kube("exec", pod, "--", "sh", "-c", probe) == "found") break;
        await Task.Delay(500);
    }
    Console.WriteLine($"converter active {pod}");
    var timer = Stopwatch.StartNew();
    Console.WriteLine(force
        ? Kube("delete", pod, "--wait=false", "--force", "--grace-period=0")
        : Kube("delete", pod, "--wait=false"));
    int attempt = force ? 2 : 1;
    var job = await WaitAsync(url, attempt);
    int mib = int.Parse(Environment.GetEnvironmentVariable("CSV_MIB")!, CultureInfo.InvariantCulture);
    if (job.GetProperty("rows").GetInt32() != mib * 1024 - 1) throw new InvalidDataException("Wrong row count.");
    string prefix = $"results/{job.GetProperty("id").GetGuid()}/";
    if (Admin("objects", prefix) != $"{prefix}attempt-{attempt}.parquet")
        throw new InvalidDataException("Expected only the successful attempt's result.");
    Console.WriteLine($"one result {timer.Elapsed.TotalSeconds:F1} s after deletion");
}

async Task SlowAsync()
{
    string url = await SubmitAsync(new SlowCsv(), Stopwatch.StartNew());
    await WaitAsync(url, 1);
}

async Task LimitsAsync()
{
    Admin("limits", client, "1", "120", "20");
    foreach (int size in new[] { 734003201, 1024 })
    {
        if (size == 1024) await SubmitAsync(new ByteArrayContent("id\n1\n"u8.ToArray()));
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var socket = new TcpClient();
        await socket.ConnectAsync(IPAddress.Loopback, 38080, timeout.Token);
        var stream = socket.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"POST {route} HTTP/1.1\r\nHost: localhost\r\nX-API-Key: {key}\r\n" +
            $"Content-Type: text/csv\r\nContent-Length: {size}\r\nExpect: 100-continue\r\n\r\n"), timeout.Token);
        using var reader = new StreamReader(stream, Encoding.ASCII);
        string? line = await reader.ReadLineAsync(timeout.Token);
        Console.WriteLine($"{size} {line}");
        if (line?.StartsWith(size == 1024 ? "HTTP/1.1 429 " : "HTTP/1.1 413 ", StringComparison.Ordinal) != true)
            throw new InvalidOperationException("Wrong first response.");
    }
}

async Task ScaleAsync()
{
    string path = Path.Join(directory, "burst.csv");
    using (var file = File.Create(path))
    {
        file.Write(Encoding.ASCII.GetBytes(string.Join(',', Enumerable.Range(0, 24).Select(i => $"c{i}")) + "\n"));
        string row = string.Concat(Enumerable.Repeat("123,", 23)) + "123\n";
        byte[] block = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat(row, 512)));
        for (int i = 0; i < 512; i++) file.Write(block);
    }
    if (new FileInfo(path).Length != 25165910) throw new InvalidDataException("Wrong CSV size.");

    var timer = Stopwatch.StartNew();
    int previous = -1;
    bool reachedFour = false;
    Task<string[]>? uploads = null;
    while (timer.Elapsed.TotalSeconds < 720)
    {
        string ready = Kube("get", "deployment", "worker", "-o", "jsonpath={.status.readyReplicas}");
        int count = ready.Length == 0 ? 0 : int.Parse(ready, CultureInfo.InvariantCulture);
        if (count != previous)
        {
            Console.WriteLine($"{timer.Elapsed.TotalSeconds:F1} s ready {count}");
            previous = count;
            reachedFour |= count == 4;
        }
        if (uploads == null)
        {
            if (count != 1) throw new InvalidOperationException("Expected one ready worker.");
            uploads = Task.WhenAll(Enumerable.Range(0, 10).Select(_ => SubmitAsync(new StreamContent(File.OpenRead(path)))));
        }
        if (uploads.IsCompleted)
        {
            string[] urls = await uploads;
            if (urls.Distinct(StringComparer.Ordinal).Count() != 10) throw new InvalidDataException("Duplicate Location.");
            if (reachedFour && count == 1)
            {
                foreach (string url in urls) await WaitAsync(url, 1);
                return;
            }
        }
        await Task.Delay(3000);
    }
    throw new TimeoutException("Expected 1 → 4 → 1 ready workers.");
}

internal sealed class SlowCsv : HttpContent
{
    protected override bool TryComputeLength(out long length)
    {
        length = 3 + 96 * 8192;
        return true;
    }

    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) =>
        SerializeToStreamAsync(stream, context, CancellationToken.None);

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context, CancellationToken token)
    {
        byte[] chunk = Encoding.ASCII.GetBytes(string.Concat(Enumerable.Repeat("1\n", 4096)));
        await stream.WriteAsync("id\n"u8.ToArray(), token);
        await stream.FlushAsync(token);
        for (int i = 0; i < 96; i++)
        {
            await Task.Delay(1000, token);
            await stream.WriteAsync(chunk, token);
            await stream.FlushAsync(token);
        }
    }
}
