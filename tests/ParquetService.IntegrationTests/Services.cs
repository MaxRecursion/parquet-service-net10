using System.Security.Cryptography;
using System.Text;
using Amazon.S3;
using Npgsql;

namespace ParquetService.IntegrationTests;

public sealed class Services : IAsyncLifetime
{
    internal const string Bucket = "conversions";
    internal NpgsqlDataSource DbSource { get; }
    internal AmazonS3Client S3 { get; }

    public Services()
    {
        if (!Db.Required("COMPOSE_PROJECT_NAME").StartsWith("parquet-net10-test-", StringComparison.Ordinal) ||
            Db.Required("DATABASE_URL") != "postgresql://parquet:local-db-only@127.0.0.1:45432/parquet" ||
            Db.Required("S3_ENDPOINT") != "http://127.0.0.1:48333")
            throw new InvalidOperationException("Use make integration with the isolated Compose stack.");
        DbSource = Db.Open();
        S3 = Storage.Open(Db.Required("S3_ENDPOINT"));
    }

    public async ValueTask InitializeAsync()
    {
        for (int i = 0; ; i++)
        {
            try { await S3.GetBucketLocationAsync(Bucket, TestContext.Current.CancellationToken); return; }
            catch (AmazonS3Exception) when (i < 19) { await Task.Delay(1000, TestContext.Current.CancellationToken); }
        }
    }

    public async ValueTask DisposeAsync()
    {
        S3.Dispose();
        await DbSource.DisposeAsync();
    }

    internal async Task<object?> SqlAsync(string sql, params object[] parameters)
    {
        await using var cmd = DbSource.CreateCommand(sql);
        foreach (object value in parameters) cmd.Parameters.Add(new NpgsqlParameter { Value = value });
        return await cmd.ExecuteScalarAsync(TestContext.Current.CancellationToken);
    }

    internal async Task<string> NewClientAsync(HttpClient http)
    {
        string id = Guid.CreateVersion7().ToString();
        await SqlAsync("INSERT INTO clients (id,name) VALUES ($1,'test')", id);
        string key = await KeyAsync(id, 1);
        http.DefaultRequestHeaders.Add("X-API-Key", key);
        return id;
    }

    internal async Task<string> KeyAsync(string id, int slot)
    {
        string key = System.Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        await SqlAsync("INSERT INTO api_keys (id,client_id,key_hash,slot) VALUES ($1,$2,$3,$4)",
            Guid.NewGuid().ToString(), id, SHA256.HashData(Encoding.UTF8.GetBytes(key)), slot);
        return key;
    }
}
