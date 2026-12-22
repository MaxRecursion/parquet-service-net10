using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;

namespace ParquetService.IntegrationTests;

[Collection("Before consumers")]
public sealed class AdminTests(Services services) : ApiFixture(services)
{
    private static async Task<string> AdminAsync(string[] args, string error = "", string? cwd = null, int exit = 0)
    {
        var start = new ProcessStartInfo(Path.Join(AppContext.BaseDirectory, "parquet-service"))
        {
            WorkingDirectory = cwd ?? AppContext.BaseDirectory,
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            ArgumentList = { "admin" }
        };
        start.Environment["PATH"] = AppContext.BaseDirectory + Path.PathSeparator + start.Environment["PATH"];
        foreach (string arg in args) start.ArgumentList.Add(arg);
        using var child = Process.Start(start)!;
        var stdout = child.StandardOutput.ReadToEndAsync(Token);
        var stderr = child.StandardError.ReadToEndAsync(Token);
        await child.WaitForExitAsync(Token);
        Assert.Equal(error.Length == 0 ? "" : error + "\n", await stderr);
        Assert.Equal(error.Length == 0 ? exit : 1, child.ExitCode);
        string output = await stdout;
        if (args is ["objects", _] && error.Length == 0) return output;
        if (error.Length > 0 || args[0] is not ("create" or "rotate" or "list")) Assert.True(output.Length == 0);
        return output.TrimEnd('\n');
    }

    internal static async Task CheckResultAsync(Guid id)
    {
        string prefix = $"results/{id}/";
        Assert.Equal($"{prefix}attempt-1.parquet\n", await AdminAsync(["objects", prefix]));
    }

    [Fact]
    public async Task ObjectsUnusedPrefix() =>
        Assert.Empty(await AdminAsync(["objects", $"results/{Guid.NewGuid()}/"]));

    private void UseKey(string key)
    {
        api.DefaultRequestHeaders.Remove("X-API-Key");
        api.DefaultRequestHeaders.Add("X-API-Key", key);
    }

    [Fact]
    public async Task RotateRevokeGrantAndLimits()
    {
        string name = Guid.CreateVersion7().ToString();
        string first = await AdminAsync(["create", name]);
        string second = await AdminAsync(["rotate", name]);
        await AdminAsync(["rotate", name], "Revoke an active key first.");
        string listed = await AdminAsync(["list"]);
        Assert.True(first.Length == 43 && second.Length == 43 && first != second);
        Assert.False(listed.Contains(first, StringComparison.Ordinal) || listed.Contains(second, StringComparison.Ordinal));
        var id = (string)(await stack.SqlAsync("SELECT id FROM api_keys WHERE key_hash=$1 AND slot=1",
            SHA256.HashData(Encoding.UTF8.GetBytes(first))))!;
        Assert.Matches("^[a-f0-9]{12}$", id);
        Assert.Matches($@"{id} {name} \d{{4}}-\d\d-\d\d \d\d:\d\d:\d\d(\.\d{{6}})?\+00:00 None", listed);
        string url = (await JobAsync()).GetProperty("links").GetProperty("self").GetString()!;
        UseKey(first);
        await ProblemAsync(await api.GetAsync(url, Token), 404, "not_found");
        await AdminAsync(["grant", name, owner]);
        await GetAsync(url);
        await AdminAsync(["ungrant", name, owner]);
        await ProblemAsync(await api.GetAsync(url, Token), 404, "not_found");
        await AdminAsync(["revoke", id]);
        await ProblemAsync(await api.GetAsync(Base, Token), 401, "unauthenticated");
        UseKey(second);
        await GetAsync();
        await AdminAsync(["limits", name, "1", "100", "3"]);
        await JobAsync();
        await ProblemAsync(await PostAsync(), 429, "rate_limited");
        await AdminAsync(["rotate", name]);
        Assert.Equal(2L, await stack.SqlAsync("SELECT count(*) FROM api_keys WHERE client_id=$1 AND revoked_at IS NULL", name));
    }

    [Fact]
    public async Task ArgumentErrors()
    {
        const string usage = "Use create CLIENT, rotate CLIENT, revoke KEY_ID, list, grant/ungrant READER OWNER, limits CLIENT SUBMIT READ MAX, requeue JOB or replay JOB.";
        await AdminAsync([], usage);
        await AdminAsync(["objects"], usage);
        await AdminAsync(["objects", "prefix", "extra"], usage);
        await AdminAsync(["rotate", "absent"], "Unknown client.");
        await AdminAsync(["limits", "absent", "1", "1", "1"], "Unknown client.");
        foreach (string value in new[] { "0", "2147483648", "+1", "1_0" })
            await AdminAsync(["limits", owner, "1", value, "3"], "Limits must be positive integers.");
        await AdminAsync(["limits", owner, "٢", "１００", "2147483647"]);
        Assert.Equal(true, await stack.SqlAsync("""
            SELECT submissions_per_minute=2 AND reads_per_minute=100 AND max_unfinished_jobs=2147483647 FROM clients WHERE id=$1
            """, owner));
    }

    [Fact]
    public async Task ReplayAndRequeue()
    {
        var id = (await JobAsync()).GetProperty("id").GetGuid();
        string uid = id.ToString();
        await AdminAsync(["replay", uid], "Replay needs the original input and command.");
        var job = await Jobs.ClaimAsync(stack.DbSource, id);
        await using (var conn = await stack.DbSource.OpenConnectionAsync(Token))
        await using (var tx = await conn.BeginTransactionAsync(Token))
        {
            Assert.True(await Jobs.FinishAsync(tx, job!, new(Error: new("converter_crashed")), token: Token));
            await tx.CommitAsync(Token);
        }
        var folder = Directory.CreateTempSubdirectory("parquet-net10-replay-");
        try
        {
            await AdminAsync(["replay", uid], cwd: folder.FullName);
            string dir = Path.Join(folder.FullName, uid);
            Assert.True(File.Exists(Path.Join(dir, "output.parquet")));
            Assert.True(File.Exists(Path.Join(dir, "report.json")));
            if (!OperatingSystem.IsWindows())
                Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir));
            await AdminAsync(["replay", uid], "IOException", folder.FullName);
        }
        finally { folder.Delete(true); }
        await AdminAsync(["requeue", uid]);
        await AdminAsync(["requeue", uid], "Requeue needs a failed job with its input retained.");
        var queued = await GetAsync($"{Base}/{id}");
        Assert.Equal("QUEUED", queued.GetProperty("state").GetString());
        Assert.Equal(1, queued.GetProperty("attempt").GetInt32());
        Assert.False(queued.TryGetProperty("error", out _));
        Assert.Equal(true, await stack.SqlAsync("""
            SELECT type='requeued' AND actor='admin' AND attempt=1 FROM job_events WHERE job_id=$1 ORDER BY id DESC
            """, id));
        Assert.Equal(2L, await stack.SqlAsync("SELECT count(*) FROM outbox WHERE job_id=$1 AND exchange=''", id));
    }

    [Fact]
    public async Task ReplayPropagatesSignalExit()
    {
        var id = (await JobAsync()).GetProperty("id").GetGuid();
        // Only the replay child signals itself. No converter timing or PID search is needed.
        await stack.SqlAsync("UPDATE jobs SET state='FAILED', command=$1::jsonb WHERE id=$2",
            """["/bin/sh", "-c", "kill -KILL $$"]""", id);
        var folder = Directory.CreateTempSubdirectory("parquet-net10-signal-");
        try { await AdminAsync(["replay", id.ToString()], cwd: folder.FullName, exit: 137); }
        finally { folder.Delete(true); }
    }

    [Fact]
    public async Task MissingInputRollsBackRequeue()
    {
        var id = (await JobAsync()).GetProperty("id").GetGuid();
        await stack.SqlAsync("UPDATE jobs SET state='FAILED',finished_at=now() WHERE id=$1", id);
        await stack.S3.DeleteObjectAsync(Bucket, $"inputs/{id}", Token);
        await AdminAsync(["requeue", id.ToString()], "Cannot verify input (HTTP 404).");
        Assert.Equal("FAILED", (await GetAsync($"{Base}/{id}")).GetProperty("state").GetString());
        Assert.Equal(1L, await stack.SqlAsync("SELECT count(*) FROM outbox WHERE job_id=$1", id));
        Assert.Equal(1L, await stack.SqlAsync("SELECT count(*) FROM job_events WHERE job_id=$1", id));
    }
}
