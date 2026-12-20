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

    internal static Task SendAsync(HttpContext ctx, Exception error)
    {
        string code = error switch
        {
            ConversionError e => e.Code,
            NpgsqlException or TimeoutException => "database_unavailable",
            BadHttpRequestException { StatusCode: 400 or 408 } => "disconnected",
            IOException or OperationCanceledException when ctx.RequestAborted.IsCancellationRequested => "disconnected",
            AmazonServiceException or AmazonClientException or HttpRequestException or IOException
                or OperationCanceledException => "storage_unavailable",
            _ => "internal_error"
        };
        var (status, title, detail, hint) = Catalogue[code];
        if (error is ConversionError { Message.Length: > 0 } conversion)
            (detail, hint) = (conversion.Message, conversion.Hint);
        ctx.Response.Clear();
        if (status == 413 && ctx.Features.Get<IHttpResponseFeature>() is { } response) response.ReasonPhrase = title;
        if (HttpMethods.IsPost(ctx.Request.Method)) ctx.Response.Headers.Connection = "close";
        if (status is 429 or 503)
            ctx.Response.Headers.RetryAfter = ((error as ConversionError)?.Retry ?? 5).ToString(CultureInfo.InvariantCulture);
        return JsonAsync(ctx, new
        {
            type = $"https://parquet.example/problems/{code}",
            title,
            status,
            code,
            detail,
            hint,
            correlation_id = Log.For(ctx).CorrelationId
        }, status, "application/problem+json");
    }
}
