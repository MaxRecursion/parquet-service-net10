using static ParquetService.IntegrationTests.Services;

namespace ParquetService.IntegrationTests;

[Collection("Before consumers")]
public sealed class LifecycleTests(Services stack) : IClassFixture<Services>
{
    [Fact]
    public async Task StaleLeaseAndAttemptFence()
    {
        using var api = await stack.ClientAsync();
        var id = (await SubmitAsync(api)).GetProperty("id").GetGuid();
        var db = stack.DbSource;
        var claims = await Task.WhenAll(Jobs.ClaimAsync(db, id), Jobs.ClaimAsync(db, id));
        var first = Assert.Single(claims.OfType<Job>());
        Assert.True(await Jobs.RenewAsync(db, first, TestContext.Current.CancellationToken));
        const string expire = "UPDATE jobs SET lease_until=now()-interval '1 second' WHERE id=$1";
        const string advance = "UPDATE jobs SET queued_at=now() WHERE id=$1";
        await stack.SqlAsync(expire, id);
        await Jobs.RecoverAsync(db, false);
        Assert.False(await Jobs.RenewAsync(db, first, TestContext.Current.CancellationToken));
        Assert.Equal(TimeSpan.FromSeconds(30), await stack.SqlAsync(
            "SELECT available_at-created_at FROM outbox WHERE job_id=$1 ORDER BY id DESC", id));
        Assert.Null(await Jobs.ClaimAsync(db, id));
        await stack.SqlAsync(advance, id);
        var second = await Jobs.ClaimAsync(db, id);
        Assert.Equal(2, second!.Attempt);
        var token = TestContext.Current.CancellationToken;
        await using (var conn = await db.OpenConnectionAsync(token))
        await using (var tx = await conn.BeginTransactionAsync(token))
        {
            Assert.False(await Jobs.FinishAsync(tx, first, new(new("stale", 0, "", 999, "[]")), token: token));
            Assert.True(await Jobs.FinishAsync(tx, second, new(Error: new("storage_unavailable"), Retry: true), token: token));
            await tx.CommitAsync(token);
        }
        Assert.Null(await Jobs.ClaimAsync(db, id));
        Assert.Equal(true, await stack.SqlAsync("""
            SELECT queued_at=available_at AND available_at-outbox.created_at=interval '60 seconds'
                AND error_code IS NULL AND finished_at IS NULL AND rows IS NULL
            FROM jobs JOIN outbox ON job_id=jobs.id WHERE jobs.id=$1 ORDER BY outbox.id DESC
            """, id));
        await stack.SqlAsync(advance, id);
        Assert.Equal(3, (await Jobs.ClaimAsync(db, id))!.Attempt);
        await stack.SqlAsync(expire, id);
        await Jobs.RecoverAsync(db, false);
        var job = await WaitAsync(api, id);
        Assert.Equal("FAILED", job.GetProperty("state").GetString());
        Assert.Equal("attempts_exhausted", job.GetProperty("error").GetProperty("code").GetString());
        Assert.Null(await Jobs.ClaimAsync(db, id));
    }

    [Fact]
    public async Task ResendAfterOutboxPurge()
    {
        using var api = await stack.ClientAsync();
        var id = (await SubmitAsync(api)).GetProperty("id").GetGuid();
        await stack.SqlAsync("DELETE FROM outbox WHERE job_id=$1", id);
        await Jobs.RecoverAsync(stack.DbSource, false);
        Assert.Null(await stack.SqlAsync("SELECT id FROM outbox WHERE job_id=$1", id));
        await Jobs.RecoverAsync(stack.DbSource, true);
        await Jobs.RecoverAsync(stack.DbSource, true);
        Assert.Equal(true, await stack.SqlAsync("""
            SELECT count(*)=1 AND bool_and(payload=jsonb_build_object('job_id',job_id)) FROM outbox WHERE job_id=$1
            """, id));
    }

    [Fact]
    public async Task Expiry()
    {
        using var api = await stack.ClientAsync();
        var id = (await SubmitAsync(api)).GetProperty("id").GetGuid();
        var key = (string)(await stack.SqlAsync("""
            UPDATE jobs SET state='FAILED',finished_at=now()-interval '8 days' WHERE id=$1 RETURNING input_key
            """, id))!;
        var token = TestContext.Current.CancellationToken;
        await stack.S3.GetObjectMetadataAsync(Bucket, key, token);
        await Housekeeper.SweepAsync(stack.DbSource, stack.S3, Bucket);
        await Housekeeper.SweepAsync(stack.DbSource, stack.S3, Bucket);
        var listing = await stack.S3.ListObjectsV2Async(new() { BucketName = Bucket, Prefix = key }, token);
        Assert.Empty(listing.S3Objects ?? []);
        Assert.IsType<DateTime>(await stack.SqlAsync("SELECT input_deleted_at FROM jobs WHERE id=$1", id));
        Assert.Equal(1L, await stack.SqlAsync("SELECT count(*) FROM job_events WHERE job_id=$1 AND type='expired'", id));
    }
}
