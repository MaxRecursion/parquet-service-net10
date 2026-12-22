using System.Globalization;
using ParquetService.Convert;

namespace ParquetService;

internal sealed class Log(string correlationId)
{
    internal string ClientId { get; set; } = "";
    internal string JobId { get; set; } = "";
    internal string CorrelationId { get; set; } = correlationId;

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

    internal static ILogger? Exporter { get; set; }

    internal static void Write(string logger = "Microsoft.AspNetCore.Hosting", string level = "ERROR",
        string message = "Library diagnostic")
    {
        Console.WriteLine(Line(logger, level, message));
        if (logger != "parquet_service" || Exporter == null) return;
        var ids = Telemetry.Ids;
        KeyValuePair<string, object?>[] state = [
            new("job_id", ids?.JobId ?? ""), new("client_id", ids?.ClientId ?? ""),
            new("correlation_id", ids?.CorrelationId ?? "")
        ];
        Exporter.Log(level == "INFO" ? LogLevel.Information : LogLevel.Error, default, state, null, (_, _) => message);
    }

    internal static string Line(string logger, string level, string message)
    {
        var ids = Telemetry.Ids;
        var span = Telemetry.Current;
        return Command.Json(new
        {
            ts = Timestamp(DateTime.UtcNow) + "+00:00",
            level,
            logger,
            msg = message,
            trace_id = span?.TraceId.ToString() ?? "00000000000000000000000000000000",
            span_id = span?.SpanId.ToString() ?? "0000000000000000",
            job_id = ids?.JobId ?? "",
            client_id = ids?.ClientId ?? "",
            correlation_id = ids?.CorrelationId ?? ""
        });
    }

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
