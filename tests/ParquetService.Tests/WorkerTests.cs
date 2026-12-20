using System.ComponentModel;
using System.Text;
using System.Text.Json;
using Amazon.Runtime;
using Npgsql;

namespace ParquetService.Tests;

public sealed class WorkerTests
{
    [Fact]
    public void OnlyJobTimeoutIsFinal()
    {
        foreach (var error in new Exception[] { new TaskCanceledException(), new TimeoutException(),
            new AmazonClientException("SDK"), new Win32Exception(), new IOException() })
        {
            var storage = Worker.Failure(error, expired: false);
            Assert.True(storage!.Retry);
            Assert.Equal("storage_unavailable", storage.Error!.Code);
        }
        var database = Worker.Failure(new NpgsqlException(), expired: false);
        Assert.True(database!.Retry);
        Assert.Equal("database_unavailable", database.Error!.Code);
        var timeout = Worker.Failure(new TaskCanceledException(), expired: true);
        Assert.False(timeout!.Retry);
        Assert.Equal("conversion_timeout", timeout.Error!.Code);
        Assert.Null(Worker.Failure(new JsonException(), expired: false));
    }

    [Fact]
    public void LastJobIdWins()
    {
        var id = Guid.NewGuid();
        Assert.Equal(id, Worker.JobId(Encoding.UTF8.GetBytes($$"""{"job_id":42,"job_id":"{{id}}"}""")));
        Assert.Null(Worker.JobId(Encoding.UTF8.GetBytes($$"""{"job_id":"{{id}}","job_id":null}""")));
        Assert.Null(Worker.JobId(Encoding.UTF8.GetBytes($$"""{"extra":0,"job_id":42,"job_id":"{{id}}"}""")));
    }

    [Fact]
    public void OrphanKeysFollowPythonUuid()
    {
        var id = Guid.NewGuid();
        Assert.Null(Housekeeper.OrphanId($"inputs/({id})"));
        Assert.Null(Housekeeper.OrphanId($"inputs/ {id} "));
        Assert.Equal(id, Housekeeper.OrphanId($"inputs/urn:uuid:{id}"));
        Assert.Equal(id, Housekeeper.OrphanId($"results/{{{id:N}}}/attempt-1.parquet"));
        Assert.Equal(Guid.Empty, Housekeeper.OrphanId("inputs/0x000000000000000000000000000000"));
    }

    [Fact]
    public void OnlyAnIdIsAccepted()
    {
        Guid id = Guid.NewGuid();
        Assert.Equal(id, Worker.JobId(JsonSerializer.SerializeToUtf8Bytes(new { job_id = id })));
        Assert.Null(Worker.JobId(JsonSerializer.SerializeToUtf8Bytes(new { job_id = id, attempt = 2 })));
        Assert.Null(Worker.JobId("{\"job_id\":null}"u8.ToArray()));
        Assert.Null(Worker.JobId("{\"job_id\":\"invalid\"}"u8.ToArray()));
        Assert.Null(Worker.JobId("[]"u8.ToArray()));
        Assert.Null(Worker.JobId("{"u8.ToArray()));
    }
}
