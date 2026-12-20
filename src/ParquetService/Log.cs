using System.Globalization;
using ParquetService.Convert;

namespace ParquetService;

internal sealed class Log(string correlationId)
{
    internal string ClientId { get; set; } = "";
    internal string JobId { get; set; } = "";
    internal string CorrelationId => correlationId;

    internal static Log For(HttpContext context)
    {
        if (context.Items[typeof(Log)] is Log ids) return ids;
        string? value = context.Request.Headers["X-Correlation-ID"].FirstOrDefault();
        ids = new(value is { Length: > 0 and <= 128 } && !value.AsSpan().ContainsAnyExceptInRange(' ', '~')
            ? value : Uuid7.New().ToString());
        context.Items[typeof(Log)] = ids;
        return ids;
    }

    internal static string Timestamp(DateTime time) => time.ToString(time.Microsecond == 0 && time.Millisecond == 0
        ? "yyyy-MM-dd'T'HH:mm:ss" : "yyyy-MM-dd'T'HH:mm:ss.ffffff", CultureInfo.InvariantCulture);

    internal static void Write(Log? ids = null, int status = 0, string logger = "Microsoft.AspNetCore.Hosting",
        string level = "ERROR", string? message = null) => Console.WriteLine(Command.Json(new
        {
            ts = Timestamp(DateTime.UtcNow) + "+00:00",
            level = status == 0 ? level : "INFO",
            logger = ids == null ? logger : "parquet_service",
            msg = message ?? (status == 0 ? "Library diagnostic" : $"HTTP {status}"),
            trace_id = "00000000000000000000000000000000",
            span_id = "0000000000000000",
            job_id = ids?.JobId ?? "",
            client_id = ids?.ClientId ?? "",
            correlation_id = ids?.CorrelationId ?? ""
        }));

    internal sealed class Diagnostics : ILoggerProvider
    {
        public void Dispose() { }
        public ILogger CreateLogger(string categoryName) => new Diagnostic(categoryName);
    }

    private sealed class Diagnostic(string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Warning;
        void ILogger.Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            if (IsEnabled(logLevel)) Write(logger: category, level: logLevel.ToString().ToUpperInvariant());
        }
    }
}
