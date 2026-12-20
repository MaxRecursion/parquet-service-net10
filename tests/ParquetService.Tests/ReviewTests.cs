using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ParquetService.Convert.Readers;

namespace ParquetService.Tests;

public sealed class ReviewTests : ConverterTests
{
    [Fact]
    public void FoldAndUpperMatchUnicode16Golden()
    {
        var scalars = new StringBuilder();
        for (int i = 0; i <= 0x10ffff; i++)
            if (Rune.IsValid(i)) scalars.Append(new Rune(i));
        var text = scalars.ToString();
        foreach (string line in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "unicode-golden.tsv")))
        {
            string[] fields = line.Split('\t');
            string actual = fields[0] switch
            {
                "fold" => PyCompat.Fold(text),
                "upper" => PyCompat.Upper(text),
                "decimal" => PyCompat.Digits(text),
                _ => throw new InvalidDataException()
            };
            Assert.Equal(fields[1], System.Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(actual))));
        }
        Schema(Run("꟒,ꟓ\n1,2\n"), "꟒:BIGINT ꟓ:BIGINT");
        Error(Run("꟒\n1\n", "--columns", """{"ꟓ":"BIGINT"}"""), "unknown_columns");
        Error(Run("Ɤ,ɤ\n1,2\n"), "duplicate_column_names", 1);
    }

    [Fact]
    public void InvariantGlobalizationPreservesNumbersCodePagesAndTimeZone()
    {
        Assert.True(AppContext.TryGetSwitch("System.Globalization.Invariant", out bool invariant) && invariant);
        Assert.Equal("1,234,567", PyCompat.Thousands(1234567));
        Assert.Equal("1.25", PyCompat.FloatRepr(1.25));
        Assert.Equal("café €", Encoding.GetEncoding("windows-1252").GetString([99, 97, 102, 233, 32, 128]));
        using var connection = Parquet.Connect(Folder, "512MiB", 1);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT current_setting('TimeZone')";
        Assert.Equal("UTC", cmd.ExecuteScalar());
    }

    [Theory]
    [InlineData("UTF16", 1200, 1)]
    [InlineData("utf-16", 1201, null)]
    [InlineData("u32", 12000, 1)]
    public void Utf16And32WithoutBomAreRejected(string name, int page, int? line)
    {
        var bytes = Encoding.GetEncoding(page).GetBytes("id,name\n1,Zoë\n");
        Error(RunBytes(bytes, "csv", "--encoding", name), "invalid_encoding", line);
        var envelope = Command.Dumps(new { encoding = "base64", data = System.Convert.ToBase64String(bytes) });
        Error(RunBytes(Encoding.UTF8.GetBytes(envelope), "json", "--encoding", name), "invalid_encoding", line);
    }

    [Theory]
    [InlineData("ef")]
    [InlineData("efbb")]
    public void PartialUtf8BomTinyFile(string hex)
    {
        var data = System.Convert.FromHexString(hex);
        Error(RunBytes(data, "csv"), "empty_file");
        Error(RunBytes(data, "csv", "--encoding", "utf-8-sig"), "empty_file");
        Error(RunBytes(data, "csv", "--encoding", "utf8"), "invalid_encoding", 1);
    }

    [Theory]
    [InlineData("utf.8")]
    [InlineData("utf.8.sig")]
    [InlineData("latin.1")]
    [InlineData("utf.16")]
    [InlineData("Koi8-r")]
    [InlineData("iso8859.2")]
    public void CodecLookupRejectsExtraNames(string name)
    {
        Assert.Null(Codecs.Lookup(name));
        Assert.Equal("iso8859-1", Codecs.Lookup("iso_8859.1"));
        Assert.Equal("ascii", Codecs.Lookup("ansi_x3.4.1968"));
    }

    [Fact]
    public void DecodeErrorWinsOnLongMalformedCsvLines()
    {
        var line = Encoding.ASCII.GetBytes("a\n\"x\"y" + new string('z', 20000));
        Error(RunBytes([.. line, 255], "csv"), "invalid_encoding", 2);
        Error(RunBytes([.. line, 129], "csv", "--encoding", "cp1252"), "invalid_encoding", 2);
        Error(RunBytes([.. line, 10, 255], "csv"), "invalid_encoding", 3);
    }

    [Fact]
    public void DecodeWindowIncludesBomAndDefersSurrogatePrefixes()
    {
        const string prefix = "a\n\"x\"y\n";
        foreach (var enc in new[] { Encoding.UTF8, Encoding.Unicode, Encoding.UTF32 })
        {
            int unit = enc.GetByteCount("a");
            var raw = enc.GetBytes(prefix.PadRight((8192 - enc.GetPreamble().Length) / unit, 'z'));
            Error(RunBytes([.. enc.GetPreamble(), .. raw, 255, 255, 255, 255], "csv", "--encoding",
                unit == 1 ? "utf-8-sig" : enc.WebName), "csv_malformed", 2);
        }
        var bytes = Encoding.ASCII.GetBytes(prefix.PadRight(8190, 'z'));
        Error(RunBytes([.. bytes, 0xed, 0xa0, 0x80], "csv"), "csv_malformed", 2);
        var cr = Encoding.ASCII.GetBytes("a,b\n1,2,".PadRight(8191, 'q'));
        Error(RunBytes([.. cr, 13, 255], "csv"), "invalid_encoding", 2);
    }

    [Fact]
    public void WideCsvRecordsUseBoundedMemory()
    {
        // Exclude one-time codec and Unicode table initialization regardless of test order.
        File.WriteAllText(Input, "a,b");
        Assert.Single(CsvReader.Read(Input, new Options(), Folder));
        File.WriteAllText(Input, "a,b\n" + new string(',', 1000000) + "\n" + string.Concat(Enumerable.Repeat("x,", 1000000)));
        long before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<ConversionError>(() => CsvReader.Read(Input, new Options(), Folder).ToArray());
        long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
        Assert.True(allocated < 1000000, $"Allocated {allocated} bytes");
        Assert.Equal("Line 3 has 1000001 fields but the header has 2.", error.Message);
        Error(Run("a,b\n,,,,\"never closed"), "csv_malformed", 2);
    }

    [Theory]
    [InlineData("decimal(١٨,٢)", "DECIMAL(18,2)")]
    [InlineData("DECIMAL(１８,２)", "DECIMAL(18,2)")]
    [InlineData("bıgint", "BIGINT")]
    [InlineData("ınteger", "INTEGER")]
    [InlineData("timeﬆamp", "TIMESTAMP")]
    public void CanonicalTypeUnicode(string name, string expected) => Assert.Equal(expected, Options.CanonicalType(name));

    [Fact]
    public void ColumnsJsonLimits()
    {
        string Message(string json) => Error(Run("a\n1", "--columns", json), "invalid_option").GetProperty("message").GetString()!;
        var deep = new string('[', 5000) + new string(']', 5000);
        Assert.Equal("columns must be a non-empty JSON object.", Message(deep));
        Assert.Equal("Column 'a' has an unsupported type.", Message("{\"a\":" + deep + "}"));
        Assert.Equal("columns is not valid JSON.", Message("{\"a\":" + new string('1', 4301) + "}"));
        Assert.Equal("Column 'a' has an unsupported type.", Message("{\"a\":" + new string('1', 4300) + "}"));
    }

    [Theory]
    [InlineData("-Q1 2024")]
    [InlineData("-1Q")]
    [InlineData("-.5x")]
    [InlineData("-١Q")]
    public void CliDashValues(string value) => Schema(Run("a\n1", "--job-id", value), "a:BIGINT");

    [Theory]
    [InlineData("1_0")]
    [InlineData("٢")]
    [InlineData("99999999999")]
    public void CliThreadsInt(string threads)
    {
        // Only exercise argument parsing for the huge count on an unrestricted host.
        // The container comparison runs the conversion with a native task limit.
        if (threads == "99999999999") Error(Run("", "--threads", threads), "empty_file");
        else Schema(Run("a\n1", "--threads", threads), "a:BIGINT");
    }

    private int Invoke(params string[] args) => Command.Run(["--input", Input, "--format", "csv",
        "--output", Output, "--report", Report, .. args]);

    [Theory]
    [InlineData("--hel", 0)]
    [InlineData("-h", 0)]
    [InlineData("--help", 0)]
    [InlineData("--h", 2)]
    [InlineData("--he", 2)]
    public void CliHelpPrefix(string token, int exit)
    {
        Assert.Equal(exit, Invoke(token, "true"));
        Assert.False(File.Exists(Report));
    }

    [Theory]
    [InlineData("--sheet", "-h")]
    [InlineData("--sheet", "--help")]
    [InlineData("--job-id", "--hel")]
    [InlineData("--job-id", "-h 1")]
    [InlineData("--job-id", "--sheet=a b")]
    [InlineData("--date-format", "--help")]
    [InlineData("--", "--help")]
    public void HelpCannotSupplyAValue(string option, string value)
    {
        Assert.Equal(2, Invoke(option, value));
        Assert.False(File.Exists(Report));
    }

    [Fact]
    public void HelpRespectsEarlierParseErrors()
    {
        Assert.Equal(2, Invoke("--threads", "abc", "--help"));
        Assert.Equal(2, Invoke("--help=x"));
        Assert.Equal(2, Invoke("--hel=x"));
        Assert.Equal(0, Invoke("-hx"));
        Assert.Equal(0, Invoke("--help", "--threads", "abc"));
        Assert.False(File.Exists(Report));
    }

    [Theory]
    [InlineData("c3")]
    [InlineData("e1")]
    [InlineData("e180")]
    [InlineData("f0")]
    [InlineData("f09f")]
    public void InvalidLeadBeforeSurrogateIsNotDeferred(string hex)
    {
        byte[] lead = System.Convert.FromHexString(hex);
        byte[] head = Encoding.ASCII.GetBytes("a\n\"x\"y\n".PadRight(8189 - lead.Length, 'z'));
        Error(RunBytes([.. head, 10, .. lead, 0xed, 0xa0, 10], "csv"), "invalid_encoding", 4);
    }

    [Theory]
    [InlineData("\n")]
    [InlineData("\r")]
    [InlineData("\r\n")]
    public void OverlongQuotedCellEndsAtPhysicalBreak(string end)
    {
        var raw = Encoding.ASCII.GetBytes("a\n\"" + new string('x', Normalise.MaxChars) + end + new string('y', 20000));
        Error(RunBytes([.. raw, 255, 10], "csv"), "csv_malformed", 2);
    }

    [Theory]
    [InlineData(",", "empty_column_names")]
    [InlineData(",b", "duplicate_column_names")]
    public void HeaderValidationHasNoDataRowCeiling(string field, string code)
    {
        File.WriteAllText(Input, "a" + string.Concat(Enumerable.Repeat(field, Normalise.MaxChars)));
        var error = Assert.Throws<ConversionError>(() =>
            Normalise.Run(CsvReader.Read(Input, new Options(), Folder), new Options(), Output));
        Assert.Equal(code, error.Code);
    }

    [Fact]
    public void HeaderlessFirstRecordStopsRetainingCells()
    {
        using (var writer = File.CreateText(Input))
        {
            string cell = new('x', 1000000);
            for (int i = 0; i < 32; i++) writer.Write(cell + ",");
        }
        long before = GC.GetAllocatedBytesForCurrentThread();
        var error = Assert.Throws<ConversionError>(() => CsvReader.Read(Input, new Options(Header: false), Folder).ToArray());
        Assert.True(GC.GetAllocatedBytesForCurrentThread() - before < 16 << 20);
        Assert.Equal("row_too_large", error.Code);
    }

    [Fact]
    public void FirstDataBudgetExcludesTheStrippedBom()
    {
        File.WriteAllText(Input, "\"\ufeffa\"," + new string('x', Normalise.MaxChars - 1));
        var opts = new Options(Header: false);
        Assert.Equal(1, Normalise.Run(CsvReader.Read(Input, opts, Folder), opts, Output).Rows);
    }

    [Fact]
    public void LongCsvBlocksPreserveQuotesUnicodeAndBoundaries()
    {
        string text = new string('y', 250000) + "😀\"z\r\nx";
        File.WriteAllText(Input, "a😀b\n1😀\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"\n");
        var rows = CsvReader.Read(Input, new Options(Delimiter: "😀"), Folder).ToArray();
        Row(rows[1].Item2, "1", text);
    }

    [Fact]
    public void CustomTemporalCastUsesSamePredicateAsValidation()
    {
        const string csv = "a,b\n1,2024-31-01\n2,2024-12-01\n";
        foreach (var flags in new[] { Array.Empty<string>(), new[] { "--columns", """{"b":"DATE"}""" } })
        {
            Schema(Run(csv, ["--date-format", "%Y-%d-%m", .. flags]), "a:BIGINT b:DATE");
            var rows = Rows("SELECT b::VARCHAR FROM read_parquet({file})");
            Row(rows[0], "2024-01-31");
            Row(rows[1], "2024-12-01");
        }
        Schema(Run("a,b\n1,2024-31-01 10:00\n", "--timestamp-format", "%Y-%d-%m %H:%M"), "a:BIGINT b:TIMESTAMP");
        Row(Assert.Single(Rows("SELECT b::VARCHAR FROM read_parquet({file})")), "2024-01-31 10:00:00");
        var error = Error(Run("a,b\n1,2024-32-01\n", "--columns", """{"b":"DATE"}""", "--date-format", "%Y-%d-%m"),
            "value_does_not_fit", 2);
        Assert.Equal("b", error.GetProperty("column").GetString());
    }

    [Theory]
    [InlineData("SELECT * FROM absent_table", "CatalogException")]
    [InlineData("SELEC 1", "ParserException")]
    public void PrepareErrorsKeepOnlyTheClass(string sql, string expected)
    {
        using var con = Parquet.Connect(Folder, "512MiB", 1);
        var ex = Assert.Throws<DuckDB.NET.Data.DuckDBException>(() => Parquet.Execute(con, sql));
        Assert.Equal(expected, Command.DuckError(ex));
    }

    [Fact]
    public void OutputSymlinkReportsPermissionException()
    {
        string job = Directory.CreateDirectory(Path.Combine(Folder, "job")).FullName;
        string link = Path.Combine(job, "out.parquet");
        File.CreateSymbolicLink(link, "../outside.parquet");
        File.WriteAllText(Input, "a\n1\n");
        Assert.Equal(3, Invoke("--output", link));
        var error = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Report)).GetProperty("error");
        Assert.Equal("PermissionException inside the converter.", error.GetProperty("message").GetString());
        Assert.False(File.Exists(Path.Combine(Folder, "outside.parquet")));
    }

    [Fact]
    public void StderrJsonFormat()
    {
        var saved = Console.Error;
        using var buffer = new StringWriter(CultureInfo.InvariantCulture);
        try
        {
            Console.SetError(buffer);
            Error(RunBytes("""{"é":"x"}"""u8.ToArray(), "json"), "json_invalid");
        }
        finally { Console.SetError(saved); }
        Assert.Equal("""{"error": "json_invalid", "line": null, "message": "Unknown field '\u00e9' in the JSON object."}""",
            buffer.ToString().TrimEnd());
    }

    [Fact]
    public void ReportWriteCrashExit()
    {
        File.WriteAllText(Input, "a\n1");
        Assert.Equal(1, Invoke("--report", Path.Combine(Folder, "missing", "r.json")));
        Assert.True(File.Exists(Output));
    }

    [Fact]
    public async Task DefaultMemoryLimitIgnoresGcBudget()
    {
        const string key = "TEST_PARENT_MEMORY_LIMIT";
        if (Environment.GetEnvironmentVariable(key) is string parent)
        {
            Assert.Equal(96L << 20, GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
            Assert.Equal(parent, Command.DefaultMemoryLimit());
            return;
        }
        using var proc = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            Path.Combine(Environment.GetEnvironmentVariable("DOTNET_ROOT") ?? "", "dotnet"))
        {
            WorkingDirectory = Folder,
            ArgumentList = { typeof(ReviewTests).Assembly.Location, "-method", $"{typeof(ReviewTests).FullName}.{nameof(DefaultMemoryLimitIgnoresGcBudget)}" },
            Environment = { [key] = Command.DefaultMemoryLimit(), ["DOTNET_GCHeapHardLimit"] = "6000000" }
        })!;
        await proc.WaitForExitAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, proc.ExitCode);
    }

    [Theory]
    [InlineData("--threads", "0", "SyntaxException", "Connect")]
    [InlineData("--memory-limit", "1'GB", "ParserException", "Connect")]
    public void DuckDbErrorTypeAndWhere(string option, string value, string type, string method)
    {
        File.WriteAllText(Input, "a\n2026-13-01\n");
        Assert.Equal(3, Invoke(option, value));
        var error = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Report)).GetProperty("error");
        Assert.Equal(type + " inside the converter.", error.GetProperty("message").GetString());
        var frames = error.GetProperty("where").EnumerateArray().Select(f => f.GetString()!).ToArray();
        Assert.InRange(frames.Length, 1, 6);
        Assert.All(frames, f => Assert.Matches(@"^\w+\.cs:[1-9]\d* in ", f));
        Assert.Contains(frames, f => f.EndsWith(" in " + method, StringComparison.Ordinal));
    }
}
