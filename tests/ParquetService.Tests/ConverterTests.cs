using System.Text;
using System.Text.Json;
using DuckDB.NET.Data;

[assembly: Xunit.v3.Parallelization(Mode = Xunit.Sdk.ParallelMode.None)] // The workbook cap is process-wide.

namespace ParquetService.Tests;

public abstract class ConverterTests : IDisposable
{
    protected string Folder { get; } = Directory.CreateTempSubdirectory("parquet-net10-").FullName;
    protected string Input => Path.Combine(Folder, "input");
    protected string Output => Path.Combine(Folder, "output.parquet");
    protected string Report => Path.Combine(Folder, "report.json");

    public void Dispose()
    {
        Directory.Delete(Folder, true);
        GC.SuppressFinalize(this);
    }

    protected JsonElement Run(string text, params string[] flags) => RunBytes(Encoding.UTF8.GetBytes(text), "csv", flags);

    protected JsonElement RunBytes(byte[] data, string format, params string[] flags)
    {
        File.WriteAllBytes(Input, data);
        return RunFile(format, flags);
    }

    protected JsonElement RunFile(string format, params string[] flags)
    {
        if (format == "xlsx" && Environment.GetEnvironmentVariable("XLSX_FIXTURES") != null)
            Xlsx.Capture(File.ReadAllBytes(Input));
        int code = Command.Run(["--input", Input, "--format", format, "--output", Output, "--report", Report,
            "--memory-limit", "512MiB", .. flags]);
        var body = JsonSerializer.Deserialize<JsonElement>(File.ReadAllText(Report));
        Assert.Equal(body.GetProperty("ok").GetBoolean() ? 0 : 2, code);
        Assert.Equal(code == 0, File.Exists(Output));
        Assert.False(Directory.Exists(Path.Combine(Folder, ".convert")));
        return body;
    }

    protected static JsonElement Error(JsonElement report, string code, int? line = null)
    {
        var error = report.GetProperty("error");
        Assert.Equal(code, error.GetProperty("code").GetString());
        Assert.Equal(line, error.GetProperty("line").Deserialize<int?>());
        return error;
    }

    protected static void Schema(JsonElement report, string expected)
    {
        var columns = report.GetProperty("schema").EnumerateArray();
        Assert.Equal(expected, string.Join(" ", columns.Select(c => c.GetProperty("name").GetString() + ":" + c.GetProperty("type").GetString())));
    }

    protected List<object?[]> Rows(string sql = "SELECT * FROM read_parquet({file})")
    {
        using var con = Parquet.Connect(Folder, "512MiB", 1);
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql.Replace("{file}", Sql.Literal(Output), StringComparison.Ordinal);
        using var r = cmd.ExecuteReader();
        List<object?[]> rows = [];
        while (r.Read())
            rows.Add(Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? null : r.GetValue(i)).ToArray());
        return rows;
    }

    protected static void Row(object?[] actual, params object?[] expected) => Assert.Equal(expected, actual);
}
