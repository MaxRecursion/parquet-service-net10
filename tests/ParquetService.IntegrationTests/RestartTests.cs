using RabbitMQ.Client;
using static ParquetService.IntegrationTests.Services;

namespace ParquetService.IntegrationTests;

// Share the FailureTests collection so no other tests submit work during an outage.
public sealed partial class FailureTests
{
    private async Task AssertSingleAttemptAsync(HttpClient api, Guid id)
    {
        var job = await WaitAsync(api, id, 25);
        Assert.Equal("SUCCEEDED", job.GetProperty("state").GetString());
        Assert.Equal(1, job.GetProperty("attempt").GetInt32());
        Assert.Equal(1L, await stack.SqlAsync("SELECT count(*) FROM outbox WHERE job_id=$1 AND exchange=''", id));
        var results = await stack.S3.ListObjectsV2Async(new() { BucketName = Bucket, Prefix = $"results/{id}/" }, Token);
        Assert.Equal($"results/{id}/attempt-1.parquet", Assert.Single(results.S3Objects).Key);
    }

    private static async Task RestartDatabaseAsync()
    {
        await ComposeAsync("restart", "postgres");
        await ComposeAsync("exec", "-T", "postgres", "timeout", "30", "sh", "-ec",
            "until pg_isready -h 127.0.0.1 -U parquet; do sleep 1; done");
    }

    [Fact]
    public async Task FirstPostAndClaimAfterRestart()
    {
        using var api = await stack.ClientAsync();
        await AssertSingleAttemptAsync(api, (await SubmitAsync(api)).GetProperty("id").GetGuid());
        await RestartDatabaseAsync();
        await AssertSingleAttemptAsync(api, (await SubmitAsync(api)).GetProperty("id").GetGuid());
    }

    [Theory]
    [InlineData("postgres")]
    [InlineData("rabbitmq")]
    public async Task RestartDuringConversion(string service)
    {
        using var api = await stack.ClientAsync();
        // Drain earlier submissions before watching for this child.
        await AssertSingleAttemptAsync(api, (await SubmitAsync(api)).GetProperty("id").GetGuid());
        const string pause = """
            while true; do
                for f in /proc/[0-9]*/cmdline; do
                    if grep -aq 'report.jso[n]' "$f" 2>/dev/null; then
                        pid=${f#/proc/}; pid=${pid%/cmdline}
                        kill -STOP "$pid" && echo "$pid" && exit 0
                    fi
                done
                sleep 0.01
            done
            """;
        var child = ComposeAsync("exec", "-T", "worker", "timeout", "15", "sh", "-c", pause);
        var id = (await SubmitAsync(api)).GetProperty("id").GetGuid();
        var pid = await child;
        try
        {
            if (service == "postgres")
            {
                await RestartDatabaseAsync();
                // The first checkout after restart is a renewal. Then break the pool again before save.
                for (int i = 0; await stack.SqlAsync(
                    "SELECT lease_until > started_at + interval '110 seconds' FROM jobs WHERE id=$1", id) is not true; i++)
                {
                    Assert.True(i < 45);
                    await Task.Delay(1000, Token);
                }
                await RestartDatabaseAsync();
            }
            else
            {
                await ComposeAsync("restart", "rabbitmq");
                await ComposeAsync("up", "-d", "--no-build", "--wait", "rabbitmq");
                await using var connection = await Messaging.ConnectAsync("test", Token);
                await using var channel = await Messaging.OpenAsync(connection, Token);
                Assert.Equal(0U, await channel.ConsumerCountAsync("conversions", Token));
            }
        }
        finally { await ComposeAsync("exec", "-T", "worker", "kill", "-CONT", pid); }
        await AssertSingleAttemptAsync(api, id);
        await AssertSingleAttemptAsync(api, (await SubmitAsync(api)).GetProperty("id").GetGuid());
    }

    [Fact]
    public async Task BrokerOutageWaitsForRecovery()
    {
        using var api = await stack.ClientAsync();
        await AssertSingleAttemptAsync(api, (await SubmitAsync(api)).GetProperty("id").GetGuid());
        await ComposeAsync("stop", "rabbitmq");
        try
        {
            for (int i = 0; ; i++)
            {
                var logs = await ComposeAsync("logs", "--no-log-prefix", "housekeeper");
                if (logs.Contains("\"level\":\"ERROR\",\"logger\":\"parquet_service\",\"msg\":\"TimeoutError\"", StringComparison.Ordinal)) break;
                Assert.True(i < 30);
                await Task.Delay(1000, Token);
            }
        }
        finally { await ComposeAsync("up", "-d", "--no-build", "--wait", "rabbitmq"); }
        await AssertSingleAttemptAsync(api, (await SubmitAsync(api)).GetProperty("id").GetGuid());
        await using var connection = await Messaging.ConnectAsync("test", Token);
        await using var channel = await Messaging.OpenAsync(connection, Token);
        Assert.Equal(1U, await channel.ConsumerCountAsync("conversions", Token));
        Assert.DoesNotContain("AlreadyClosedException", await ComposeAsync("logs", "worker"), StringComparison.Ordinal);
    }

    [Fact]
    public async Task MissingDeadQueueDoesNotBlockResend()
    {
        using var api = await stack.ClientAsync();
        await AssertSingleAttemptAsync(api, (await SubmitAsync(api)).GetProperty("id").GetGuid());
        await using var connection = await Messaging.ConnectAsync("test", Token);
        await using var channel = await Messaging.OpenAsync(connection, Token);
        // Earlier tests can leave delayed dispatches even for jobs that have already finished.
        const string drained = """
            SELECT NOT EXISTS (SELECT FROM jobs WHERE state NOT IN ('SUCCEEDED', 'FAILED'))
               AND NOT EXISTS (SELECT FROM outbox WHERE sent_at IS NULL)
            """;
        var timer = System.Diagnostics.Stopwatch.StartNew();
        while (await stack.SqlAsync(drained) is not true || await channel.MessageCountAsync("conversions", Token) != 0)
        {
            Assert.True(timer.Elapsed < TimeSpan.FromSeconds(150), "Timed out waiting for earlier jobs and messages to drain.");
            await Task.Delay(500, Token);
        }
        await ComposeAsync("stop", "worker");
        Guid id;
        try
        {
            id = (await SubmitAsync(api)).GetProperty("id").GetGuid();
            for (int i = 0; await stack.SqlAsync("SELECT sent_at FROM outbox WHERE job_id=$1", id) is not DateTime; i++)
            {
                Assert.True(i < 20);
                await Task.Delay(500, Token);
            }
            await channel.QueueDeleteAsync("conversions.dead", false, false, Token);
            await stack.SqlAsync("UPDATE outbox SET sent_at=now()-interval '2 minutes' WHERE job_id=$1", id);
            const string count = "SELECT count(*) FROM outbox WHERE job_id=$1";
            // A live backlog must prevent resends even when the queue was empty at connect.
            await Task.Delay(17000, Token);
            Assert.Equal(1L, await stack.SqlAsync(count, id));
            Assert.Equal(1U, await channel.QueuePurgeAsync("conversions", Token));
            for (int i = 0; await stack.SqlAsync(count, id) is not 2L; i++)
            {
                Assert.True(i < 25);
                await Task.Delay(1000, Token);
            }
        }
        finally { await ComposeAsync("start", "worker"); }
        Assert.Equal("SUCCEEDED", (await WaitAsync(api, id)).GetProperty("state").GetString());
    }
}
