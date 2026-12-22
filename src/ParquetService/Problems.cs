using System.Globalization;
using System.Text;
using Amazon.Runtime;
using Microsoft.AspNetCore.Http.Features;
using Npgsql;
using ParquetService.Convert;

namespace ParquetService;

internal static class Problems
{
    private const string Retry = "Try again in a few seconds.";
    internal static readonly Dictionary<string, (int Status, string Title, string Detail, string Hint)> Catalogue = new()
    {
        ["idempotency_key_reused"] = (422, "Unprocessable Content", "The key identifies a different request.", "Choose a new idempotency key."),
        ["too_many_unfinished_jobs"] = (429, "Too Many Requests", "The client has too many unfinished jobs.", Retry),
        ["service_busy"] = (503, "Service Unavailable", "The service has too many unfinished jobs.", Retry),
        ["uploads_busy"] = (503, "Service Unavailable", "All upload slots are in use.", Retry),
        ["rate_limited"] = (429, "Too Many Requests", "The request rate exceeds the client limit.", "Wait for Retry-After seconds."),
        ["invalid_option"] = (400, "Bad Request", "A conversion option is invalid.", "Check the query parameters."),
        ["invalid_page"] = (400, "Bad Request", "The page parameters are invalid.", "Use a UUID cursor and a limit from 1 to 100."),
        ["unauthenticated"] = (401, "Unauthorized", "An active API key is required.", "Send X-API-Key."),
        ["not_found"] = (404, "Not Found", "The resource was not found.", "Check the URL and access grants."),
        ["method_not_allowed"] = (405, "Method Not Allowed", "This method is not allowed.", "Check the API documentation."),
        ["result_unavailable"] = (409, "Conflict", "The job has no result.", "Check the job state and any conversion error."),
        ["result_expired"] = (410, "Gone", "The result has expired.", "Submit the file again."),
        ["body_too_large"] = (413, "Content Too Large", "The upload exceeds the size limit.", "Submit a smaller file."),
        ["unsupported_media_type"] = (415, "Unsupported Media Type", "The content type is unsupported.", "Send CSV, XLSX or JSON."),
        ["unsupported_excel_format"] = (415, "Unsupported Media Type", "This Excel format is unsupported.", "Save As → Excel Workbook (.xlsx)."),
        ["disconnected"] = (400, "Bad Request", "The upload was interrupted.", "Resubmit the entire file."),
        ["storage_unavailable"] = (503, "Service Unavailable", "Object storage is unavailable.", Retry),
        ["database_unavailable"] = (503, "Service Unavailable", "The database is unavailable.", Retry),
        ["internal_error"] = (500, "Internal Server Error", "The request failed.", "Contact support with the correlation ID."),
    };

    internal static Task JsonAsync(HttpContext ctx, object body, int status = 200, string media = "application/json")
    {
        byte[] bytes = Encoding.UTF8.GetBytes(Command.Json(body));
        ctx.Response.StatusCode = status;
        ctx.Response.ContentType = media;
        ctx.Response.ContentLength = bytes.Length;
        // A disconnected caller must not change the selected status (e.g. after receipt).
        return ctx.Response.Body.WriteAsync(bytes).AsTask();
    }

    internal static string Code(HttpContext ctx, Exception error) => error switch
    {
        ConversionError e => e.Code,
        NpgsqlException or TimeoutException => "database_unavailable",
        BadHttpRequestException { StatusCode: 400 or 408 } => "disconnected",
        IOException or OperationCanceledException when ctx.RequestAborted.IsCancellationRequested => "disconnected",
        AmazonServiceException or AmazonClientException or HttpRequestException or IOException
            or OperationCanceledException => "storage_unavailable",
        _ => "internal_error"
    };

    internal static Task SendAsync(HttpContext ctx, Exception error)
    {
        string code = Code(ctx, error);
        var (status, title, _, _) = Catalogue[code];
        ctx.Response.Clear();
        if (status is 413 or 422 && ctx.Features.Get<IHttpResponseFeature>() is { } response) response.ReasonPhrase = title;
        if (HttpMethods.IsPost(ctx.Request.Method)) ctx.Response.Headers.Connection = "close";
        if (status is 429 or 503)
            ctx.Response.Headers.RetryAfter = ((error as ConversionError)?.Retry ?? 5).ToString(CultureInfo.InvariantCulture);
        return JsonAsync(ctx, Document(code, Log.For(ctx).CorrelationId, error as ConversionError), status, "application/problem+json");
    }

    internal static object Document(string code, string correlationId, ConversionError? error = null)
    {
        var (status, title, detail, hint) = Catalogue[code];
        if (error is { Message.Length: > 0 }) (detail, hint) = (error.Message, error.Hint);
        return new
        {
            type = $"https://parquet.example/problems/{code}",
            title,
            status,
            code,
            detail,
            hint,
            correlation_id = correlationId
        };
    }
}
