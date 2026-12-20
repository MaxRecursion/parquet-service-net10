using DuckDB.NET.Data;
using static ParquetService.Convert.Sql;

namespace ParquetService.Convert;

internal static class Parquet
{
    internal static DuckDBConnection Connect(string folder, string memoryLimit, System.Numerics.BigInteger threads)
    {
        folder = Path.GetFullPath(folder);
        var con = new DuckDBConnection("Data Source=:memory:");
        try
        {
            con.Open();
            Configure(con, folder, memoryLimit, threads);
            return con;
        }
        catch
        {
            con.Dispose();
            throw;
        }
    }

    internal static void Configure(DuckDBConnection con, string folder, string memoryLimit, System.Numerics.BigInteger threads)
    {
        // Disabling external access freezes the allow-list and spill directory.
        Execute(con, $"SET temp_directory = {Literal(Path.Combine(folder, "duckdb_tmp"))}");
        Execute(con, $"SET memory_limit = {Literal(memoryLimit)}");
        Execute(con, FormattableString.Invariant($"SET threads = {threads}"));
        Execute(con, "SET preserve_insertion_order = true");
        Execute(con, "SET autoinstall_known_extensions = false");
        Execute(con, "SET autoload_known_extensions = false");
        Execute(con, "SET TimeZone = 'UTC'");
        Execute(con, $"SET allowed_directories = [{Literal(Path.TrimEndingDirectorySeparator(folder) + "/")}]");
        Execute(con, "SET enable_external_access = false");
        Execute(con, "SET lock_configuration = true");
    }

    internal static void Execute(DuckDBConnection con, string sql)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    internal static void RegisterSource(DuckDBConnection con, string path, int width)
    {
        string columns = "'line': 'BIGINT', " + string.Join(", ", Enumerable.Range(0, width).Select(i => $"'c{i}': 'VARCHAR'"));
        Execute(con, $$"""
            CREATE VIEW src AS SELECT * FROM read_csv({{Literal(path)}},
                auto_detect = false, header = false, delim = ',', quote = '"', escape = '"',
                new_line = '\n', strict_mode = true, nullstr = '', max_line_size = 10485760, buffer_size = 33554432,
                columns = {{{columns}}})
            """);
    }

    internal static void Write(DuckDBConnection con, string[] names, string[] types, Options opts,
        string output, string jobId, string sha)
    {
        string columns = string.Join(", ", names.Select((name, i) => $"{Types.Cast(types[i], $"c{i}", opts)} AS {Ident(name)}"));
        string kv = $"job_id: {Literal(jobId)}, source_sha256: {Literal(sha)}, service_version: {Literal(Command.Version)}";
        Execute(con, $"COPY (SELECT {columns} FROM src) TO {Literal(output)} (FORMAT parquet, COMPRESSION zstd, KV_METADATA {{{kv}}})");
    }

    internal static long CountRows(DuckDBConnection con, string output)
    {
        using var cmd = con.CreateCommand();
        cmd.CommandText = $"SELECT count(*) FROM read_parquet({Literal(output)})";
        return (long)cmd.ExecuteScalar()!;
    }
}
