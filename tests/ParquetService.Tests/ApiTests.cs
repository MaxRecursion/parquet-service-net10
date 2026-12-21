using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Npgsql;
using Query = ParquetService.Api.QueryString;

namespace ParquetService.Tests;

public sealed class ApiTests
{
    [Fact]
    public void ParseKeepsCaseDuplicatesBlanksAndInvalidEscapes()
    {
        Assert.Equal([("a", "1"), ("b", ""), ("c", ""), ("d", "%ZZ"), ("e", "é"), ("f", "�"),
            ("g", "x y"), ("h", "1;i=2"), ("", "x"), ("A", "="), ("a", "2")],
            Query.Parse("?a=1&b&c=&d=%ZZ&e=%C3%A9&f=%FF&&g=x+y&h=1;i=2&=x&A==&a=2"));
        Assert.Equal("invalid_option", Assert.Throws<ConversionError>(() => Query.Upload("a=1&%61=1")).Code);
        Assert.Throws<ConversionError>(() => Query.Upload("filename=x%00"));
        Assert.Equal("x", Query.Upload("%00=x")["\0"]);
        var id = Guid.NewGuid();
        Assert.Equal((10, id), Query.Page($"?limit=0&limit=1_٠&Limit=4&cursor=urn:uuid:{id}"));
        Assert.Throws<ConversionError>(() => Query.Page($"?cursor=+{id}"));
    }

    [Fact]
    public void CursorUsesPythonHexIntegerSyntaxAfterStripping()
    {
        var expected = Guid.ParseExact(new string('0', 30) + "af", "N");
        foreach (string cursor in new[]
        {
            "%2B" + new string('0', 29) + "af", new string('0', 29) + "af%20", "+" + new string('0', 29) + "af",
            "0x" + new string('0', 28) + "af", "0X_" + new string('0', 27) + "af", new string('0', 29) + "A_f",
            "urn:uuid:{" + new string('٠', 29) + "𝟢-aF}", "%E3%80%80%2B٠X_" + new string('0', 25) + "af"
        })
            Assert.Equal(expected, Query.Page("?cursor=" + cursor).Cursor);
        foreach (string prefix in new[] { "0x__", "a__b", "0_xf", "0x+x", "0x+f", "_abc", "abcd_" })
        {
            string cursor = prefix.EndsWith('_') ? prefix.PadLeft(32, '0') : prefix.PadRight(32, '0');
            Assert.Equal("invalid_page", Assert.Throws<ConversionError>(() => Query.Page("?cursor=" + cursor)).Code);
        }
    }

    [Fact]
    public void DatabaseOptionsAreDecodedAndLimitedToLibpq()
    {
        const string url = "postgresql://u:secret@db/db?";
        var settings = new NpgsqlConnectionStringBuilder(Db.ConnectionString(url +
            "sslmode=verify-full&sslrootcert=%2Fca%20cert&application_name=a%3Bb%3D1&connect_timeout=7"));
        Assert.Equal(SslMode.VerifyFull, settings.SslMode);
        Assert.Equal("/ca cert", settings.RootCertificate);
        Assert.Equal("a;b=1", settings.ApplicationName);
        Assert.Equal(7, settings.Timeout);
        Assert.Equal(0, settings.CommandTimeout);
        Assert.Equal("secret", settings.Password);
        foreach (string option in new[] { "LogParameters=true", "unknown=secret", "sslmode=secret", "connect_timeout=secret" })
        {
            var error = Assert.Throws<Db.DatabaseOptionException>(() => Db.ConnectionString(url + option));
            Assert.Contains("DATABASE_URL", error.Message, StringComparison.Ordinal);
            Assert.DoesNotContain("secret", error.ToString(), StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ConnectionStringDecodesPartsWithoutTreatingCredentialsAsSettings()
    {
        var cs = new NpgsqlConnectionStringBuilder(Db.ConnectionString("postgresql://a%40b:p%3A%3B%3D@db/a%20b"));
        Assert.Equal("a@b", cs.Username);
        Assert.Equal("p:;=", cs.Password);
        Assert.Equal("db", cs.Host);
        Assert.Equal(5432, cs.Port);
        Assert.Equal("a b", cs.Database);
        Assert.Equal(45432, new NpgsqlConnectionStringBuilder(Db.ConnectionString("postgresql://a:b@localhost:45432/db")).Port);
        Assert.Throws<FormatException>(() => Db.ConnectionString("postgresql+psycopg://a:b@db/x"));
    }

    [Fact]
    public void MonotonicInOneMillisecondAndOnClockRollback()
    {
        long now = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
        var previous = Uuid7.New(now);
        for (int i = 0; i < 10000; i++)
        {
            var next = Uuid7.New(now - i % 2);
            Assert.Equal(7, next.Version);
            Assert.InRange(next.Variant, 8, 11);
            Assert.True(previous.ToByteArray(true).AsSpan().SequenceCompareTo(next.ToByteArray(true)) < 0);
            previous = next;
        }
    }

    [Fact]
    public void TimestampPrecision()
    {
        var time = new DateTime(2026, 12, 19, 1, 2, 3, DateTimeKind.Utc);
        Assert.Equal("2026-12-19T01:02:03", Log.Timestamp(time));
        Assert.Equal("2026-12-19T01:02:03.120000", Log.Timestamp(time.AddMilliseconds(120)));
    }

    [Fact]
    public void FirstPrintableAsciiCorrelationIsCached()
    {
        foreach (var (value, valid) in new[] { ("", false), ("\t", false), ("é", false), ("a\x7f", false),
            (new string('x', 129), false), (" ~", true), (new string('x', 128), true) })
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Headers["X-Correlation-ID"] = new[] { value, "second" };
            var id = Log.For(ctx).CorrelationId;
            if (valid) Assert.Equal(value, id);
            else Assert.Equal(7, Guid.Parse(id).Version);
            ctx.Request.Headers.Clear();
            Assert.Equal(id, Log.For(ctx).CorrelationId);
        }
    }

    [Fact]
    public async Task CatalogueAndPrivateErrors()
    {
        foreach (var (code, (status, title, detail, hint)) in Problems.Catalogue)
        {
            var ctx = new DefaultHttpContext();
            ctx.Request.Method = "POST";
            ctx.Request.Headers["X-Correlation-ID"] = "batch";
            using var stream = new MemoryStream();
            ctx.Response.Body = stream;
            await Problems.SendAsync(ctx, new ConversionError(code));
            Assert.Equal(status, ctx.Response.StatusCode);
            Assert.Equal("application/problem+json", ctx.Response.ContentType);
            Assert.Equal(stream.Length, ctx.Response.ContentLength);
            Assert.Equal("close", ctx.Response.Headers.Connection.ToString());
            Assert.Equal(status is 429 or 503 ? "5" : "", ctx.Response.Headers.RetryAfter.ToString());
            Assert.Equal(Command.Json(new
            {
                type = $"https://parquet.example/problems/{code}",
                title,
                status,
                code,
                detail,
                hint,
                correlation_id = "batch"
            }), Encoding.UTF8.GetString(stream.ToArray()));
        }
        foreach (Exception error in new Exception[] { new NpgsqlException("sensitive"), new InvalidOperationException("sensitive") })
        {
            var ctx = new DefaultHttpContext();
            using var stream = new MemoryStream();
            ctx.Response.Body = stream;
            await Problems.SendAsync(ctx, error);
            var body = JsonElement.Parse(stream.ToArray());
            Assert.DoesNotContain("sensitive", body.GetRawText(), StringComparison.Ordinal);
            Assert.Equal(7, body.GetProperty("correlation_id").GetGuid().Version);
            Assert.Equal(error is NpgsqlException ? 503 : 500, ctx.Response.StatusCode);
        }
    }
}
