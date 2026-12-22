using System.Buffers.Text;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Npgsql;
using ParquetService.Convert;

namespace ParquetService;

internal static class Admin
{
    private const string Usage = "Use create CLIENT, rotate CLIENT, revoke KEY_ID, list, grant/ungrant READER OWNER, limits CLIENT SUBMIT READ MAX, requeue JOB or replay JOB.";
    private static int Fail(string message) { Console.Error.WriteLine(message); return 1; }
    private static string Time(object value) => value is DateTime time ? Log.Timestamp(time).Replace('T', ' ') + "+00:00" : "None";

    internal static (string Id, string Secret) NewKey() =>
        (System.Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(6)),
            Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(32)));

    internal static async Task<int> RunAsync(string[] args)
    {
        if (args is ["objects", ..])
        {
            if (args.Length != 2) return Fail(Usage);
            using var s3 = Storage.Open(Db.Required("S3_ENDPOINT"));
            string bucket = Environment.GetEnvironmentVariable("S3_BUCKET") ?? "conversions";
            var objects = s3.Paginators.ListObjectsV2(new() { BucketName = bucket, Prefix = args[1] });
            await foreach (var obj in objects.S3Objects) Console.WriteLine(obj.Key);
            return 0;
        }

        await using var db = Db.Open();
        await using var conn = await db.OpenConnectionAsync();
        await using var tx = await conn.BeginTransactionAsync();

        async Task<int> ExecuteAsync(string sql, params object[] values)
        {
            await using var cmd = new NpgsqlCommand(sql, conn, tx);
            foreach (object value in values) cmd.Parameters.Add(new NpgsqlParameter { Value = value });
            return await cmd.ExecuteNonQueryAsync();
        }

        switch (args)
        {
            case ["create" or "rotate", var client]:
                if (args[0] == "create")
                    await ExecuteAsync("INSERT INTO clients (id, name) VALUES ($1, $1) ON CONFLICT DO NOTHING", client);
                await using (var check = new NpgsqlCommand("SELECT clients.id FROM clients WHERE clients.id = $1 FOR UPDATE", conn, tx))
                {
                    check.Parameters.Add(new NpgsqlParameter { Value = client });
                    if (await check.ExecuteScalarAsync() is not string { Length: > 0 }) return Fail("Unknown client.");
                }
                SortedSet<short> free = [1, 2];
                await using (var slots = new NpgsqlCommand(
                    "SELECT api_keys.slot FROM api_keys WHERE api_keys.client_id = $1 AND api_keys.revoked_at IS NULL", conn, tx))
                {
                    slots.Parameters.Add(new NpgsqlParameter { Value = client });
                    await using var rows = await slots.ExecuteReaderAsync();
                    while (await rows.ReadAsync()) free.Remove(rows.GetInt16(0));
                }
                if (free.Count == 0) return Fail("Revoke an active key first.");
                var (keyId, secret) = NewKey();
                await ExecuteAsync("INSERT INTO api_keys (id, client_id, slot, key_hash) VALUES ($1, $2, $3, $4)",
                    keyId, client, free.Min, SHA256.HashData(Encoding.UTF8.GetBytes(secret)));
                await tx.CommitAsync();
                Console.WriteLine(secret);
                return 0;
            case ["revoke", var id]:
                await ExecuteAsync("UPDATE api_keys SET revoked_at=now() WHERE api_keys.id = $1 AND api_keys.revoked_at IS NULL", id);
                break;
            case ["list"]:
                await using (var list = new NpgsqlCommand(
                    "SELECT api_keys.id, api_keys.client_id, api_keys.created_at, api_keys.revoked_at FROM api_keys", conn, tx))
                await using (var rows = await list.ExecuteReaderAsync())
                    while (await rows.ReadAsync()) Console.WriteLine($"{rows[0]} {rows[1]} {Time(rows[2])} {Time(rows[3])}");
                break;
            case ["grant" or "ungrant", var reader, var owner]:
                await ExecuteAsync(args[0] == "grant"
                    ? "INSERT INTO read_grants (reader_id, owner_id) VALUES ($1, $2) ON CONFLICT DO NOTHING"
                    : "DELETE FROM read_grants WHERE read_grants.reader_id = $1 AND read_grants.owner_id = $2", reader, owner);
                break;
            case ["limits", var client, var submit, var read, var max]:
                if (!Positive(submit, out int s) || !Positive(read, out int r) || !Positive(max, out int m))
                    return Fail("Limits must be positive integers.");
                if (await ExecuteAsync("""
                    UPDATE clients SET submissions_per_minute=$1, reads_per_minute=$2, max_unfinished_jobs=$3 WHERE clients.id = $4
                    """, s, r, m, client) == 0) return Fail("Unknown client.");
                break;
            case ["requeue" or "replay", var uid]:
                using (var s3 = Storage.Open(Db.Required("S3_ENDPOINT")))
                {
                    string bucket = Environment.GetEnvironmentVariable("S3_BUCKET") ?? "conversions";
                    Guid jobId = PyCompat.Uuid(uid);
                    if (args[0] == "replay") return await ReplayAsync(tx, jobId, s3, bucket);
                    string? key = await Jobs.RequeueAsync(tx, jobId);
                    if (key == null) return Fail("Requeue needs a failed job with its input retained.");
                    // Keep the row locked against retention until storage confirms the input.
                    try { await s3.GetObjectMetadataAsync(bucket, key); }
                    catch (AmazonS3Exception error) when ((int)error.StatusCode > 0)
                    {
                        return Fail($"Cannot verify input (HTTP {(int)error.StatusCode}).");
                    }
                }
                break;
            default: return Fail(Usage);
        }
        await tx.CommitAsync();
        return 0;
    }

    private static bool Positive(string value, out int number) =>
        int.TryParse(PyCompat.Digits(value), NumberStyles.None, CultureInfo.InvariantCulture, out number) && number > 0;

    private static async Task<int> ReplayAsync(NpgsqlTransaction tx, Guid id, AmazonS3Client s3, string bucket)
    {
        await using var cmd = new NpgsqlCommand($"SELECT {Jobs.Columns} FROM jobs WHERE jobs.id = @id", tx.Connection, tx);
        cmd.Parameters.AddWithValue("id", id);
        Job job;
        await using (var row = await cmd.ExecuteReaderAsync())
        {
            if (!await row.ReadAsync()) throw new InvalidOperationException();
            job = Job.Read(row);
            if (job.CommandLine is not { Length: > 0 } || row["input_deleted_at"] != DBNull.Value)
                return Fail("Replay needs the original input and command.");
        }
        string folder = id.ToString();
        if (OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        if (Path.Exists(folder)) throw new IOException();
        Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await Storage.DownloadAsync(s3, bucket, job.InputKey, folder, CancellationToken.None);
        var start = new ProcessStartInfo(job.CommandLine[0]) { WorkingDirectory = folder };
        foreach (string arg in job.CommandLine.Skip(1)) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        await child.WaitForExitAsync();
        return child.ExitCode;
    }
}
