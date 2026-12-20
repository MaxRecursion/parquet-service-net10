using System.Globalization;
using System.Text;
using System.Text.Json;
using ParquetService.Convert.Readers;

namespace ParquetService.Tests;

public sealed class CompatibilityTests : ConverterTests
{
    [Fact]
    public void DuckDbExtensionsAndCopy()
    {
        using var con = new DuckDB.NET.Data.DuckDBConnection("Data Source=:memory:");
        con.Open();
        // duckdb_extensions() enumerates the local repository, even with autoload off.
        Parquet.Execute(con, $"SET extension_directory = {Sql.Literal(Folder)}");
        Parquet.Configure(con, Folder, "256MiB", 1);
        using var cmd = con.CreateCommand();
        cmd.CommandText = "SELECT extension_name, loaded FROM duckdb_extensions()";
        HashSet<string> loaded = [];
        using (var r = cmd.ExecuteReader())
            while (r.Read())
                if (r.GetBoolean(1)) loaded.Add(r.GetString(0));
        Assert.Contains("parquet", loaded);
        Assert.Contains("icu", loaded);
        cmd.CommandText = "SELECT current_setting('TimeZone')";
        Assert.Equal("UTC", cmd.ExecuteScalar());
        cmd.CommandText = "SELECT current_setting('autoinstall_known_extensions') OR current_setting('autoload_known_extensions')";
        Assert.Equal(false, cmd.ExecuteScalar());
        Parquet.Execute(con, $"COPY (SELECT 42) TO {Sql.Literal(Output)} (FORMAT parquet, COMPRESSION zstd)");
        Assert.Equal(1, Parquet.CountRows(con, Output));
    }

    [Fact]
    public void StoredCommand()
    {
        var opts = Options.Parse("csv", new Dictionary<string, string>
        {
            ["delimiter"] = "tab",
            ["encoding"] = "Windows 1252",
            ["header"] = "true",
            ["columns"] = """{"b":"decimal(18, 2)","é":"VAR CHAR"}"""
        });
        string[] expected = ["parquet-service", "convert", "--input", "input", "--format", "csv", "--output", "output.parquet",
            "--report", "report.json", "--delimiter", "\t", "--encoding", "cp1252", "--columns", """{"b":"DECIMAL(18,2)","é":"VARCHAR"}""",
            "--job-id", "J", "--source-sha256", "S", "--memory-limit", "1024MiB", "--threads", "2"];
        Assert.Equal(expected, Command.CommandArgs("input", "csv", "output.parquet", "report.json", opts, "J", "S", "1024MiB", 2));
    }

    [Theory]
    [InlineData(@"bad\u0000")]
    [InlineData(@"bad\udfff")]
    [InlineData(@"bad\ud800")]
    public void BadJsonbColumnName(string name)
    {
        var e = Error(Run("a\n1", "--columns", "{\"" + name + "\":\"BIGINT\"}"), "invalid_option");
        Assert.Contains("invalid character", e.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("base64")]
    [InlineData("rot13")]
    [InlineData("hex")]
    [InlineData("bz2")]
    [InlineData("zlib")]
    [InlineData("quopri")]
    [InlineData("uu")]
    [InlineData("iso2022_jp")]
    [InlineData("unknown")]
    public void UnsupportedCodecs(string name)
    {
        var e = Error(Run("a\n1", "--encoding", name), "invalid_option");
        Assert.Equal($"Unknown character encoding '{name}'.", e.GetProperty("message").GetString());
    }

    [Theory]
    [InlineData("shift-jis", "shift_jis")]
    [InlineData("UTF8", "utf-8")]
    [InlineData("LATIN-1", "iso8859-1")]
    [InlineData("UTF-16LE", "utf-16-le")]
    [InlineData("ANSI X3.4-1968", "ascii")]
    [InlineData("_windows ++ 1252_", "cp1252")]
    public void Aliases(string alias, string name) => Assert.Equal(name, Codecs.Lookup(alias));

    // CPython 3.14.11 bytes.decode(strict). A dash marks a decoding error.
    [Fact]
    public void SingleByteGolden()
    {
        foreach (string row in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "single-byte.tsv")))
        {
            var fields = row.Split('\t');
            string name = fields[0];
            Assert.Equal(name, Codecs.Lookup(name));
            string[] expected = fields[1].Split(' ');
            Assert.Equal(256, expected.Length);
            for (int i = 0; i < 256; i++)
            {
                var decoded = Decode(name, [(byte)i]);
                Assert.Equal(expected[i], decoded == null ? "-" : ((int)Assert.Single(decoded)).ToString("X4", CultureInfo.InvariantCulture));
            }
        }
    }

    [Fact]
    public void MultiByteGoldenUsesConverterSemantics()
    {
        foreach (string row in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "multi-byte.tsv")))
        {
            var fields = row.Split('\t');
            Assert.Equal(fields[0], Codecs.Lookup(fields[0]));
            string? decoded = Decode(fields[0], System.Convert.FromHexString(fields[1]));
            Assert.Equal(fields[2], decoded == null ? "-" : System.Convert.ToHexStringLower(Encoding.UTF8.GetBytes(decoded)));
        }
    }

    private string? Decode(string name, byte[] bytes)
    {
        File.WriteAllBytes(Input, bytes);
        try
        {
            using var reader = Codecs.Open(Input, name);
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException) { return null; }
    }

    [Theory]
    [InlineData("it's", "\"it's\"")]
    [InlineData("both'\"", "'both\\'\"'")]
    [InlineData("é😀", "'é😀'")]
    [InlineData("tab\t\0\u200b\\\u007f\u00a0", @"'tab\t\x00\u200b\\\x7f\xa0'")]
    public void Repr(string input, string expected) => Assert.Equal(expected, PyCompat.Repr(input));

    [Theory]
    [InlineData(1e3, "1000.0")]
    [InlineData(1e15, "1000000000000000.0")]
    [InlineData(1e16, "1e+16")]
    [InlineData(1.2345678901234568e17, "1.2345678901234568e+17")]
    [InlineData(1e-5, "1e-05")]
    [InlineData(1e-4, "0.0001")]
    [InlineData(-0d, "-0.0")]
    [InlineData(double.Epsilon, "5e-324")]
    [InlineData(double.PositiveInfinity, "inf")]
    public void FloatRepr(double value, string expected) => Assert.Equal(expected, PyCompat.FloatRepr(value));

    [Fact]
    public void CodePointsAndCaseFold()
    {
        Error(Run("Straße,STRASSE\n"), "duplicate_column_names", 1);
        Schema(Run("c😀🚀d\n1🚀2\n", "--delimiter", "🚀"), "c😀:BIGINT d:BIGINT");
        Assert.Contains("c😀", File.ReadAllText(Report));
        Error(Run("a,b\n" + new string('x', 1048576) + ",y"), "row_too_large", 2);
        Error(Run("a\n" + new string('x', 1048577)), "csv_malformed", 2);
    }

    [Fact]
    public void CsvStrictRecords()
    {
        File.WriteAllText(Input, "a,b\r\n1,2\r3,4\n5,\"x\r\ny\"\n6,ab\"c");
        var rows = CsvReader.Read(Input, new Options(), Folder).ToArray();
        Assert.Equal(new long[] { 1, 2, 3, 4, 6 }, rows.Select(r => r.Item1));
        Assert.Equal("x\r\ny", rows[3].Item2[1]);
        Assert.Equal("ab\"c", rows[4].Item2[1]);
        var e = Error(Run("a\n\"b\"x"), "csv_malformed", 2);
        Assert.Contains("',' expected after '\"'", e.GetProperty("message").GetString());
    }

    [Fact]
    public void InternalFailureIsSanitised()
    {
        File.WriteAllText(Input, "a\nprivate\n");
        Assert.Equal(3, Command.Run(["--input", Input, "--format", "csv", "--output", Output, "--report", Report,
            "--memory-limit", "private"]));
        var json = File.ReadAllText(Report);
        Assert.DoesNotContain("private", json);
        var error = JsonSerializer.Deserialize<JsonElement>(json).GetProperty("error");
        Assert.Equal("internal_error", error.GetProperty("code").GetString());
        Assert.Contains(error.GetProperty("where").EnumerateArray(), f => f.GetString()!.Contains(".cs:", StringComparison.Ordinal));
    }

    [Fact]
    public void PythonCsvGoldenCorpus()
    {
        // Python converter reports and DuckDB rows from the seeded comparison corpus.
        foreach (string row in File.ReadLines(Path.Combine(AppContext.BaseDirectory, "csv-golden.tsv")))
        {
            string[] fields = row.Split('\t');
            var report = Run(JsonSerializer.Deserialize<string>(fields[0])!, "--job-id", "sample'job", "--source-sha256", "1234");
            var stable = report.EnumerateObject().Where(p => p.Name != "timings").ToDictionary(p => p.Name, p => p.Value);
            Assert.Equal(fields[1], Command.Json(stable));
            if (report.GetProperty("ok").GetBoolean()) Assert.Equal(fields[2], Command.Json(Rows()));
        }
    }

    [Theory]
    [InlineData("NaN")]
    [InlineData("Infinity")]
    [InlineData("-Infinity")]
    public void NonFiniteColumnTypes(string token)
    {
        var error = Error(Run("a\n1", "--columns", "{\"NaN\":" + token + "}"), "invalid_option");
        Assert.Equal("Column 'NaN' has an unsupported type.", error.GetProperty("message").GetString());
    }

    [Fact]
    public void UsageErrorsReturnTwoWithoutReport()
    {
        Assert.Equal(2, Command.Run(["--input", Input, "--report", Report]));
        Assert.Equal(2, Command.Run(["--input", Input, "--report", Report, "--format", "other", "--output", Output]));
        Assert.False(File.Exists(Report));
    }
}
