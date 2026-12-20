using System.Globalization;
using System.Text;
using Amazon.S3;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Npgsql;
using ParquetService.Convert;

namespace ParquetService.Api;

internal static class Endpoints
{
    private const int MaxTargetBytes = 65535;
    internal const string Base = "/v1/conversions";
    internal const string Xlsx = "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    internal const string Parquet = "application/vnd.apache.parquet";
    private const string JobPath = Base + @"/{job_id:regex(^[0-9a-fA-F]{{8}}-?[0-9a-fA-F]{{4}}-?[0-9a-fA-F]{{4}}-?[0-9a-fA-F]{{4}}-?[0-9a-fA-F]{{12}}\z)}";

    internal static async Task RunAsync()
    {
        await using var db = Db.Open();
        await using (var check = db.CreateCommand("SELECT content_type FROM jobs LIMIT 0"))
            await check.ExecuteNonQueryAsync();
        using var s3 = Storage.Open(Db.Required("S3_ENDPOINT"));
        string bucket = Environment.GetEnvironmentVariable("S3_BUCKET") ?? "conversions";
        long maxBytes = long.Parse(Environment.GetEnvironmentVariable("MAX_UPLOAD_BYTES") ?? "734003200", CultureInfo.InvariantCulture);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders().AddProvider(new Log.Diagnostics());
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(30));
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.ListenAnyIP(8000, listener => listener.Protocols = HttpProtocols.Http1);
            o.Limits.MaxRequestBodySize = null;
            // Kestrel counts the entire line. Check the raw target separately for shorter methods.
            o.Limits.MaxRequestLineSize = MaxTargetBytes + "POST  HTTP/1.1\r\n".Length;
            o.Limits.MaxRequestHeadersTotalSize = 1 << 20;
            o.Limits.MaxRequestHeaderCount = 1000;
            o.RequestHeaderEncodingSelector = _ => Encoding.Latin1;
            o.AddServerHeader = false;
        });
        builder.Services.AddRouting(o => o.SetParameterPolicy<Microsoft.AspNetCore.Routing.Constraints.RegexInlineRouteConstraint>("regex"));
        builder.Services.AddEndpointsApiExplorer();
        builder.Services.AddOpenApi();
        await using var app = builder.Build();
        app.Use(ObserveAsync);
        Docs.Map(app);
        MapRoutes(app, new ApiKeys(db), db, s3, bucket, maxBytes);
        await app.RunAsync();
    }

    internal static Guid JobId(HttpContext ctx) => Guid.ParseExact(
        ((string)ctx.Request.RouteValues["job_id"]!).Replace("-", "", StringComparison.Ordinal), "N");

    internal static void MapRoutes(WebApplication app, IAuthenticator auth, NpgsqlDataSource db,
        AmazonS3Client s3, string bucket, long maxBytes)
    {
        // A single HttpContext would select the RequestDelegate overload, invisible to API Explorer.
        app.MapGet("/healthz", (HttpContext ctx, CancellationToken _) => Problems.JsonAsync(ctx, "ok")).WithName("Health");
        app.MapPost(Base, async (HttpContext ctx, CancellationToken token) =>
        {
            var client = await auth.AuthenticateAsync(ctx);
            var input = Preflight(ctx, client, maxBytes);
            // Phase d takes the upload slot and debits the submit bucket here.
            var (size, digest) = await Storage.UploadAsync(s3, bucket, input.InputKey,
                ctx.Request.BodyReader, maxBytes, token);
            // Never delete on a DB failure. A lost commit reply leaves the outcome unknown.
            var job = await Jobs.CreateAsync(db, input, size, digest);
            ctx.Response.Headers.Location = $"{Base}/{job.Id}";
            await Problems.JsonAsync(ctx, job.Public, 202);
        }).WithName("Submit");
        app.MapGet(Base, async (HttpContext ctx, CancellationToken _) =>
        {
            var client = await auth.AuthenticateAsync(ctx);
            var (limit, cursor) = QueryString.Page(ctx.Request.QueryString.Value);
            await Problems.JsonAsync(ctx, await Jobs.HistoryAsync(db, client.Id, limit, cursor));
        }).WithName("History");
        app.MapGet(JobPath, async (HttpContext ctx, CancellationToken _) =>
        {
            var client = await auth.AuthenticateAsync(ctx);
            var job = await Jobs.LookupAsync(db, client.Id, JobId(ctx));
            await Problems.JsonAsync(ctx, job.Public);
        }).WithName("Status");
        app.MapGet(JobPath + "/result", async (HttpContext ctx, CancellationToken _) =>
        {
            var client = await auth.AuthenticateAsync(ctx);
            var job = await Jobs.LookupAsync(db, client.Id, JobId(ctx));
            await DownloadAsync(ctx, db, s3, bucket, client.Id, job);
        }).WithName("Result");
    }

    private static Submission Preflight(HttpContext ctx, Principal client, long maxBytes)
    {
        var request = ctx.Request;
        var parts = (request.Headers.ContentType.FirstOrDefault() ?? "").Split(';', 2);
        string media = parts[0].Trim().ToLowerInvariant();
        string format = media switch
        {
            "text/csv" => "csv",
            "application/json" => "json",
            Xlsx => "xlsx",
            "application/vnd.ms-excel" or "application/vnd.ms-excel.sheet.binary.macroenabled.12" =>
                throw new ConversionError("unsupported_excel_format"),
            _ => throw new ConversionError("unsupported_media_type")
        };
        var query = QueryString.Upload(request.QueryString.Value);
        query.Remove("filename", out var filename);
        var options = Options.Parse(format, query);
        string contentType = parts.Length == 1 ? media : media + ";" + parts[1].Trim();
        var ids = Log.For(ctx);
        var input = new Submission(Uuid7.New(), client.Id, format, contentType, options, filename, ids.CorrelationId);
        ids.JobId = input.Id.ToString();
        // Phase d checks replay before declared size, then client and global capacity.
        if ((request.ContentLength ?? 0) > maxBytes) throw new ConversionError("body_too_large");
        return input;
    }

    private static async Task DownloadAsync(HttpContext ctx, NpgsqlDataSource db, AmazonS3Client s3, string bucket,
        string reader, Job job)
    {
        if (job.State != "SUCCEEDED") throw new ConversionError("result_unavailable");
        if (job.OutputDeletedAt != null) throw new ConversionError("result_expired");
        var token = ctx.RequestAborted;
        using var obj = await Storage.CallAsync(() => s3.GetObjectAsync(bucket, job.OutputKey, token), token);
        ctx.Response.ContentType = Parquet;
        ctx.Response.ContentLength = job.OutputBytes;
        ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"{job.Id}.parquet\"";
        byte[] buffer = new byte[256 << 10];
        long bytes = 0;
        int n;
        while ((n = await Storage.CallAsync(() => obj.ResponseStream.ReadAsync(buffer, token).AsTask(), token)) > 0)
        {
            await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, n), token);
            bytes += n;
        }
        token.ThrowIfCancellationRequested();
        if (bytes != job.OutputBytes) throw new IOException();
        // Aborting here would discard bytes still buffered by Kestrel.
        try
        {
            await using var conn = await db.OpenConnectionAsync();
            await using var tx = await conn.BeginTransactionAsync();
            await Jobs.EventAsync(tx, job, "downloaded", reader);
            await tx.CommitAsync();
        }
        catch (Exception error)
        {
            Log.Write(Log.For(ctx), message: $"Download audit failed: {error.GetType().Name}");
        }
    }

    private static bool MatchesCase(string path) =>
        path is Base or "/healthz" or "/openapi.json" or "/docs" or "/redoc" ||
        path.StartsWith("/docs/", StringComparison.Ordinal) ||
        (path.StartsWith(Base + "/", StringComparison.Ordinal) &&
         (path.LastIndexOf('/') == Base.Length || path.EndsWith("/result", StringComparison.Ordinal)));

    private static async Task ObserveAsync(HttpContext ctx, RequestDelegate next)
    {
        var ids = Log.For(ctx);
        string path = ctx.Request.Path.Value ?? "";
        try
        {
            if (ctx.Features.Get<IHttpRequestFeature>()?.RawTarget.Length > MaxTargetBytes)
            {
                ctx.Response.StatusCode = StatusCodes.Status414UriTooLong;
                ctx.Response.Headers.Connection = "close";
                return;
            }
            // ASP.NET routes also match trailing slashes and case variants.
            if (path.EndsWith('/') || !MatchesCase(path))
                throw new ConversionError("not_found");
            await next(ctx);
            if (!ctx.Response.HasStarted && ctx.Response.StatusCode is 404 or 405)
                throw new ConversionError(ctx.Response.StatusCode == 404 ? "not_found" : "method_not_allowed");
        }
        catch (Exception error)
        {
            if (ctx.Response.HasStarted) { ctx.Abort(); return; }
            await Problems.SendAsync(ctx, error);
            if (ctx.Response.StatusCode == 500) Log.Write();
        }
        finally
        {
            if (path != "/healthz") Log.Write(ids, ctx.Response.StatusCode);
        }
    }
}
