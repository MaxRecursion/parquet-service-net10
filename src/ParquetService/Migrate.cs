using Npgsql;

namespace ParquetService;

internal static class Migrate
{
    internal static async Task RunAsync(string[] args)
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "migrations");
        var files = Directory.GetFiles(directory, "*.up.sql").Order(StringComparer.Ordinal).ToArray();
        var versions = files.Select(path => Path.GetFileName(path)[..4]).ToList();
        bool up = args is [] or ["up"];
        int target = args switch
        {
            [] or ["up"] => versions.Count,
            ["down", "0" or "0000"] => 0,
            ["down", var version] when versions.Contains(version) => versions.IndexOf(version) + 1,
            _ => throw new ArgumentException("Expected up or down <version>.")
        };
        if (versions.Count == 0) throw new InvalidOperationException();

        await using var db = Db.Open();
        await using var conn = await db.OpenConnectionAsync();
        // A session lock spans the individual commits. This command owns the connection until exit.
        await using var setup = new NpgsqlCommand("""
            SELECT pg_advisory_lock(714129);
            CREATE TABLE IF NOT EXISTS schema_migrations (version text PRIMARY KEY);
            SELECT version FROM schema_migrations ORDER BY version
            """, conn);
        int current = 0;
        await using (var rows = await setup.ExecuteReaderAsync())
        {
            await rows.NextResultAsync();
            while (await rows.ReadAsync())
            {
                if (current >= versions.Count || rows.GetString(0) != versions[current])
                    throw new InvalidOperationException("Unknown migration history.");
                current++;
            }
        }
        if (!up && current < target) throw new InvalidOperationException();
        while (current != target)
        {
            int index = up ? current : current - 1;
            var path = up ? files[index] : files[index][..^7] + ".down.sql";
            await using var tx = await conn.BeginTransactionAsync();
            await using var ddl = new NpgsqlCommand(await File.ReadAllTextAsync(path), conn, tx);
            await ddl.ExecuteNonQueryAsync();
            await using var record = new NpgsqlCommand(up
                ? "INSERT INTO schema_migrations (version) VALUES (@v)"
                : "DELETE FROM schema_migrations WHERE version = @v", conn, tx);
            record.Parameters.AddWithValue("v", versions[index]);
            await record.ExecuteNonQueryAsync();
            await tx.CommitAsync();
            current += up ? 1 : -1;
        }
    }
}
