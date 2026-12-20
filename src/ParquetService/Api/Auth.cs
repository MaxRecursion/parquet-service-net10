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

internal sealed class ApiKeys(NpgsqlDataSource db) : IAuthenticator
{
    public async Task<Principal> AuthenticateAsync(HttpContext context)
    {
        var key = context.Request.Headers["X-API-Key"].FirstOrDefault();
        if (string.IsNullOrEmpty(key)) throw new ConversionError("unauthenticated");
        await using var cmd = db.CreateCommand("""
            SELECT clients.* FROM clients JOIN api_keys ON clients.id = api_keys.client_id
            WHERE api_keys.key_hash = @hash AND api_keys.revoked_at IS NULL
            """);
        cmd.Parameters.AddWithValue("hash", SHA256.HashData(Encoding.UTF8.GetBytes(key)));
        await using var row = await cmd.ExecuteReaderAsync();
        if (!await row.ReadAsync()) throw new ConversionError("unauthenticated");
        string id = (string)row["id"];
        var ids = Log.For(context);
        ids.ClientId = id;
        if (context.Request.RouteValues.ContainsKey("job_id"))
            ids.JobId = Endpoints.JobId(context).ToString();
        // Phase d charges authenticated GETs here, including invalid pages and invisible jobs.
        return new(id, row["submissions_per_minute"] as int? ?? 10, row["max_unfinished_jobs"] as int? ?? 20);
    }
}
