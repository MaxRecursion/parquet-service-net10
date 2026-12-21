using System.Globalization;
using Npgsql;

namespace ParquetService;

internal sealed class Db : IAsyncDisposable
{
    internal static string Required(string name) =>
        Environment.GetEnvironmentVariable(name) ?? throw new InvalidOperationException(name);

    private readonly NpgsqlDataSource pool = NpgsqlDataSource.Create(ConnectionString(Required("DATABASE_URL")));

    internal static Db Open() => new();
    public ValueTask DisposeAsync() => pool.DisposeAsync();

    // Like pool_pre_ping, retry only the checkout. Replaying application SQL could duplicate a commit.
    internal async Task<NpgsqlConnection> OpenConnectionAsync(CancellationToken token = default)
    {
        var conn = await pool.OpenConnectionAsync(token);
        try
        {
            await using var ping = new NpgsqlCommand("SELECT 1", conn);
            await ping.ExecuteNonQueryAsync(token);
            return conn;
        }
        catch (NpgsqlException error) when (!token.IsCancellationRequested &&
            (conn.State == System.Data.ConnectionState.Broken || error.IsTransient))
        {
            pool.Clear();
            await conn.DisposeAsync();
            return await pool.OpenConnectionAsync(token);
        }
        catch
        {
            await conn.DisposeAsync();
            throw;
        }
    }

    internal async Task CheckSchemaAsync()
    {
        await using var conn = await OpenConnectionAsync();
        await using var check = new NpgsqlCommand("SELECT content_type FROM jobs LIMIT 0", conn);
        await check.ExecuteNonQueryAsync();
    }

    internal static string ConnectionString(string url)
    {
        var uri = new Uri(url, UriKind.Absolute);
        var credentials = uri.UserInfo.Split(':', 2);
        if (uri.Scheme != "postgresql" || uri.Host.Length == 0 || credentials.Length != 2 ||
            uri.AbsolutePath.Length < 2 || uri.Fragment.Length != 0)
            throw new FormatException();
        var settings = new NpgsqlConnectionStringBuilder
        {
            Host = uri.IdnHost,
            Port = uri.Port < 0 ? 5432 : uri.Port,
            Username = Uri.UnescapeDataString(credentials[0]),
            Password = Uri.UnescapeDataString(credentials[1]),
            Database = Uri.UnescapeDataString(uri.AbsolutePath[1..]),
            MaxPoolSize = 15,
            GssEncryptionMode = GssEncryptionMode.Disable,
            Timeout = 30,
            CommandTimeout = 0 // Like psycopg, wait for locks until release or cancellation.
        };
        foreach (var (name, value) in Api.QueryString.Parse(uri.Query))
        {
            try { Apply(settings, name, value); }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException)
            {
                throw new DatabaseOptionException("Invalid DATABASE_URL query parameter value.");
            }
        }
        return settings.ConnectionString;
    }

    // Only expose libpq settings. Never pass arbitrary names through to the Npgsql indexer.
    private static void Apply(NpgsqlConnectionStringBuilder settings, string name, string value)
    {
        switch (name)
        {
            case "sslmode":
                settings.SslMode = value switch
                {
                    "disable" => SslMode.Disable,
                    "allow" => SslMode.Allow,
                    "prefer" => SslMode.Prefer,
                    "require" => SslMode.Require,
                    "verify-ca" => SslMode.VerifyCA,
                    "verify-full" => SslMode.VerifyFull,
                    _ => throw new FormatException()
                };
                break;
            case "sslrootcert": settings.RootCertificate = value; break;
            case "sslcert": settings.SslCertificate = value; break;
            case "sslkey": settings.SslKey = value; break;
            case "sslpassword": settings.SslPassword = value; break;
            case "sslnegotiation": settings.SslNegotiation = Enum.Parse<SslNegotiation>(value, true); break;
            case "channel_binding": settings.ChannelBinding = Enum.Parse<ChannelBinding>(value, true); break;
            case "gssencmode": settings.GssEncryptionMode = Enum.Parse<GssEncryptionMode>(value, true); break;
            case "krbsrvname": settings.KerberosServiceName = value; break;
            case "application_name": settings.ApplicationName = value; break;
            case "client_encoding": settings.ClientEncoding = value; break;
            case "connect_timeout": settings.Timeout = int.Parse(value, CultureInfo.InvariantCulture); break;
            case "options": settings.Options = value; break;
            case "passfile": settings.Passfile = value; break;
            case "target_session_attrs": settings.TargetSessionAttributes = value; break;
            case "keepalives": settings.TcpKeepAlive = value switch { "1" => true, "0" => false, _ => throw new FormatException() }; break;
            case "keepalives_idle": settings.TcpKeepAliveTime = int.Parse(value, CultureInfo.InvariantCulture); break;
            case "keepalives_interval": settings.TcpKeepAliveInterval = int.Parse(value, CultureInfo.InvariantCulture); break;
            default: throw new DatabaseOptionException("Unsupported DATABASE_URL query parameter.");
        }
    }

    internal sealed class DatabaseOptionException(string message) : Exception(message);
}
