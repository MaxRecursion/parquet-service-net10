using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ParquetService.Convert.Readers;
using static System.Convert;

namespace ParquetService.Tests;

public sealed class JsonReaderTests : ConverterTests
{
    private const string Csv = "name,value\n\"a/b+c\",1\nZoë 😀,2\n";
    private JsonElement Json(string body, params string[] flags) => RunBytes(Encoding.UTF8.GetBytes(body), "json", flags);

    [Fact]
    public void KeysInAnyOrderAndEscapedBase64()
    {
        string data = ToBase64String(Encoding.UTF8.GetBytes(Csv));
        var body = Command.Json(new { encoding = "base64", filename = "x.csv", data });
        Json(body.Replace("/", "\\/", StringComparison.Ordinal).Replace("+", "\\u002B", StringComparison.Ordinal)
            .Replace("=", "\\u003d", StringComparison.Ordinal));
        Assert.Collection(Rows(), r => Row(r, "a/b+c", 1L), r => Row(r, "Zoë 😀", 2L));
    }

    [Fact]
    public void TextEncodingWithEveryEscape()
    {
        string envelope = Command.Dumps(new { data = "k,n\n\"q\"\"\t\b\f/é 😀\",1\n", encoding = "text" });
        Assert.Equal("""{"data": "k,n\n\"q\"\"\t\b\f/\u00e9 \ud83d\ude00\",1\n", "encoding": "text"}""", envelope);
        Json(envelope);
        Row(Assert.Single(Rows()), "q\"\t\b\f/é 😀", 1L);
    }

    [Theory]
    [InlineData(4096, @"\n", 4110)]
    [InlineData(4095, @"\n\n", 4111)]
    [InlineData(4096, @"\u0041", 4116)]
    public void JsonSmallEscapeOffset(int length, string escape, int offset)
    {
        var error = Error(Json("{\"filename\":\"" + new string('x', length) + escape + "\"}"), "json_invalid");
        Assert.Contains($"byte {offset}:", error.GetProperty("message").GetString());
        error = Error(Json("{\"" + new string('k', 4096) + "\\t\":\"x\"}"), "json_invalid");
        Assert.Contains("byte 4099:", error.GetProperty("message").GetString());
    }

    [Fact]
    public void SurrogatePairEscape()
    {
        Json("""{"encoding":"text","data":"k\n\ud83d\ude00\n"}""");
        Row(Assert.Single(Rows()), "😀");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(5)]
    [InlineData(7)]
    public void EscapesStraddlingChunkBoundaries(int chunk)
    {
        File.WriteAllText(Input, """{"data":"a\u002Bb\/c\ud83d\ude00\n","encoding":"text"}""");
        Assert.Equal(new Dictionary<string, string> { ["data"] = "", ["encoding"] = "text" }, JsonReader.Extract(Input, Output, chunk));
        Assert.Equal("a+b/c😀\n", File.ReadAllText(Output));
    }

    [Fact]
    public void Base64InSmallChunksWithLineBreaks()
    {
        var bytes = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat(Csv, 50)));
        File.WriteAllText(Input, ToBase64String(bytes, Base64FormattingOptions.InsertLineBreaks)
            .Replace("\r\n", "\n", StringComparison.Ordinal) + "\n");
        JsonReader.DecodeBase64(Input, Output, 3);
        Assert.Equal(bytes, File.ReadAllBytes(Output));
        File.WriteAllText(Input, "QR==");
        JsonReader.DecodeBase64(Input, Output, 1);
        Assert.Equal("A", File.ReadAllText(Output));
    }

    [Theory]
    [InlineData("""{"data":"x","encoding":"text","extra":"1"}""")]
    [InlineData("""{"data":"x"}""")]
    [InlineData("""{"data":"x","encoding":"hex"}""")]
    [InlineData("""{"data":1,"encoding":"text"}""")]
    [InlineData("""{"data":"x","encoding":"text"} trailing""")]
    [InlineData("""{"data":"x\q","encoding":"text"}""")]
    [InlineData("""{"data":"\ud83d","encoding":"text"}""")]
    [InlineData("""{"data":"never closed""")]
    [InlineData("""{"data":"x","data":"y","encoding":"text"}""")]
    [InlineData("{\"data\":\"a\nb\",\"encoding\":\"text\"}")]
    [InlineData("""{"data":"QQ==QQ==","encoding":"base64"}""", "json_invalid_base64")]
    [InlineData("""{"data":"QQ","encoding":"base64"}""", "json_invalid_base64")]
    [InlineData("""{"data":"Q-_A","encoding":"base64"}""", "json_invalid_base64")]
    [InlineData("[1,2]")]
    public void MalformedJsonFailsWithACode(string raw, string code = "json_invalid") => Error(Json(raw), code);

    [Fact]
    public void EncodingParameterRejectedForTextData() =>
        Error(Json("""{"data":"a\n1\n","encoding":"text"}""", "--encoding", "latin-1"), "invalid_option");

    [Fact]
    public void Base64CsvInAnotherCharset()
    {
        string body = Command.Json(new { data = ToBase64String(Encoding.Latin1.GetBytes("name\nKöln\n")), encoding = "base64" });
        Error(Json(body), "invalid_encoding", 2);
        Json(body, "--encoding", "cp1252");
        Row(Assert.Single(Rows()), "Köln");
    }

    [Fact]
    public async Task CommandLineExitCodes()
    {
        File.WriteAllText(Input, "a,b\n1,2,3\n");
        using var proc = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "parquet-service"))
        {
            WorkingDirectory = Folder,
            ArgumentList = { "convert", "--input", "input", "--format", "csv", "--output", "out.parquet", "--report", "report.json" },
            RedirectStandardError = true
        })!;
        await proc.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, proc.ExitCode);
        Error(JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Report)), "csv_field_count", 2);
        Assert.False(File.Exists(Path.Combine(Folder, "out.parquet")));
        Assert.False(Directory.Exists(Path.Combine(Folder, ".convert")));
    }

    [Fact]
    public async Task LargeEnvelopeFitsInLimitedManagedHeap()
    {
        // 300 MiB of base64 in a single string. Both the header and each row
        // are multiples of three bytes, so only complete quartets are repeated.
        const int rows = 25600;
        var block = Encoding.ASCII.GetBytes(ToBase64String(Encoding.ASCII.GetBytes(new string('x', 9215) + "\n")));
        using (var file = File.Create(Input))
        {
            file.Write("{\"encoding\":\"base64\",\"data\":\"aWQK"u8);
            for (int i = 0; i < rows; i++) file.Write(block);
            file.Write("\"}"u8);
        }
        using var proc = Process.Start(new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "parquet-service"))
        {
            WorkingDirectory = Folder,
            ArgumentList = { "convert", "--input", "input", "--format", "json", "--output", "out.parquet",
                "--report", "report.json", "--types", "text", "--memory-limit", "512MiB" },
            Environment = { ["DOTNET_GCHeapHardLimit"] = "6000000" } // 96 MiB, hexadecimal.
        })!;
        await proc.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, proc.ExitCode);
        Assert.Equal(rows, JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Report)).GetProperty("rows").GetInt32());
    }
}
