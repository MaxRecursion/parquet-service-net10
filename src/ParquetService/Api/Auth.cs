using System.Security.Cryptography;
using System.Text;
using Npgsql;
using ParquetService.Convert;

namespace ParquetService.Api;

internal sealed record Principal(string Id, int Rate, int Maximum);

internal interface IAuthenticator
{
    Task<Principal> AuthenticateAsync(HttpContext context);
}

internal sealed class ApiKeys(Db db) : IAuthenticator
{
    public async Task<Principal> AuthenticateAsync(HttpContext context)
    {
        var key = context.Request.Headers["X-API-Key"].FirstOrDefault();
        if (string.IsNullOrEmpty(key)) throw new ConversionError("unauthenticated");
        var (client, reads) = await LookupAsync(key);
        var ids = Log.For(context);
        ids.ClientId = client.Id;
        if (context.Request.RouteValues.ContainsKey("job_id"))
            ids.JobId = Endpoints.JobId(context).ToString();
        if (HttpMethods.IsGet(context.Request.Method)) await Limits.ConsumeAsync(db, client.Id, "read", reads);
        return client;
    }

    private async Task<(Principal Client, int Reads)> LookupAsync(string key)
    {
        await using var conn = await db.OpenConnectionAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT clients.* FROM clients JOIN api_keys ON clients.id = api_keys.client_id
            WHERE api_keys.key_hash = @hash AND api_keys.revoked_at IS NULL
            """, conn);
        cmd.Parameters.AddWithValue("hash", SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        await using var row = await cmd.ExecuteReaderAsync();
        if (!await row.ReadAsync()) throw new ConversionError("unauthenticated");
        return (new Principal((string)row["id"], row["submissions_per_minute"] as int? ?? 10,
            row["max_unfinished_jobs"] as int? ?? 20), row["reads_per_minute"] as int? ?? 120);
    }
}
