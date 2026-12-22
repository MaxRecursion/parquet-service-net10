using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using System.Text;
using OpenTelemetry;
using OpenTelemetry.Context.Propagation;
using OpenTelemetry.Exporter;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace ParquetService;

internal sealed class Telemetry : IDisposable
{
    private const string Name = "parquet_service.telemetry";
    private static readonly ActivitySource Source = new(Name);
    private static readonly TraceContextPropagator W3C = new();
    private static readonly Meter Meter = new(Name);
    private static readonly Histogram<double> Wait = Meter.CreateHistogram<double>("parquet_queue_wait_seconds");
    private static readonly Histogram<double> Duration = Meter.CreateHistogram<double>("parquet_conversion_seconds");
    private static readonly Histogram<long> Size = Meter.CreateHistogram<long>("parquet_input_bytes");
    private static readonly Counter<long> Failures = Meter.CreateCounter<long>("parquet_failures_total");
    internal static readonly Gauge<long> Dead = Meter.CreateGauge<long>("parquet_dead_letters");
    private static readonly Gauge<long> Counts = Meter.CreateGauge<long>("parquet_jobs");
    internal static readonly Gauge<double> Queued = Meter.CreateGauge<double>("parquet_oldest_queued_job_seconds");
    internal static readonly Gauge<double> Unsent = Meter.CreateGauge<double>("parquet_outbox_oldest_unsent_seconds");

    internal static void Input(long bytes, string format) => Size.Record(bytes, new KeyValuePair<string, object?>("format", format));
    internal static void Claimed(TimeSpan wait, string format) => Wait.Record(wait.TotalSeconds, new KeyValuePair<string, object?>("format", format));
    internal static void Finished(TimeSpan duration, string format, string outcome) =>
        Duration.Record(duration.TotalSeconds, new("format", format), new("outcome", outcome));
    internal static void Failed(string code) => Failures.Add(1, new KeyValuePair<string, object?>("code", code));
    internal static void Count(long count, string state) => Counts.Record(count, new KeyValuePair<string, object?>("state", state));

    private readonly TracerProvider traces;
    private readonly MeterProvider? metrics;
    private readonly ILoggerFactory? logs;

    internal static Telemetry Start(string role) => new(role);

    private Telemetry(string role)
    {
        var resource = ResourceBuilder.CreateDefault().AddService(role,
            serviceInstanceId: Dns.GetHostName(), autoGenerateServiceInstanceId: false);
        var builder = Sdk.CreateTracerProviderBuilder().SetResourceBuilder(resource)
            .AddSource(Name); // Default sampler: parent-based always-on, OTEL_TRACES_SAMPLER overrides.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT")))
        {
            static void Http(OtlpExporterOptions options) => options.Protocol = OtlpExportProtocol.HttpProtobuf;
            builder.AddOtlpExporter(Http);
            // Python's default: a measurement inside a sampled span keeps its trace id as an exemplar.
            metrics = Sdk.CreateMeterProviderBuilder().SetResourceBuilder(resource).AddMeter(Name)
                .SetExemplarFilter(ExemplarFilterType.TraceBased)
                .AddOtlpExporter((options, reader) =>
                {
                    Http(options);
                    reader.TemporalityPreference = MetricReaderTemporalityPreference.Cumulative;
                    reader.PeriodicExportingMetricReaderOptions.ExportIntervalMilliseconds = 5000;
                }).Build();
            // Only this category uses the exporter. Framework diagnostics stay on stdout.
            logs = LoggerFactory.Create(logging => logging.AddOpenTelemetry(options =>
            {
                options.SetResourceBuilder(resource);
                options.IncludeFormattedMessage = true;
                options.AddOtlpExporter(Http);
            }));
            Log.Exporter = logs.CreateLogger("parquet_service");
        }
        // Receipt and dispatch need a real span even when export is disabled.
        traces = builder.Build();
    }

    public void Dispose()
    {
        Log.Exporter = null;
        logs?.Dispose();
        metrics?.Dispose();
        traces.Dispose();
    }

    internal static Activity? Current => Activity.Current?.Source == Source ? Activity.Current : null;
    internal static Log? Ids => Current?.GetCustomProperty(Name) as Log;

    internal static async Task SpanAsync(string name, ActivityKind kind, ActivityContext parent, Log ids, Func<Task> work)
    {
        // Isolate even a root span from Kestrel's hosting Activity. The async boundary
        // restores the caller's execution context on return.
        Activity.Current = null;
        using var span = Source.StartActivity(name, kind, parent);
        span?.SetCustomProperty(Name, ids);
        try { await work(); }
        catch
        {
            span?.SetStatus(ActivityStatusCode.Error);
            throw;
        }
        finally
        {
            span?.SetTag("correlation_id", ids.CorrelationId);
            if (ids.ClientId.Length > 0) span?.SetTag("client_id", ids.ClientId);
            if (ids.JobId.Length > 0 || ids.ClientId.Length > 0) span?.SetTag("job_id", ids.JobId);
        }
    }

    internal static ActivityContext Extract(IHeaderDictionary headers) =>
        W3C.Extract(default, headers, (h, key) => h[key].FirstOrDefault() is string value ? [value] : []).ActivityContext;

    internal static ActivityContext Extract(Dictionary<string, string> headers) =>
        W3C.Extract(default, headers, (h, key) => h.TryGetValue(key, out var value) ? [value] : []).ActivityContext;

    internal static string? Header(IDictionary<string, object?>? headers, string key) =>
        headers?.TryGetValue(key, out var value) == true && value is byte[] bytes ? Encoding.UTF8.GetString(bytes) : null;

    internal static ActivityContext Extract(IDictionary<string, object?>? headers) =>
        W3C.Extract(default, headers, (h, key) => Header(h, key) is string value ? [value] : []).ActivityContext;

    internal static Dictionary<string, string> Headers()
    {
        Dictionary<string, string> headers = [];
        if (Current is { } span)
            W3C.Inject(new(span.Context, default), headers, (h, key, value) => h[key] = value);
        return headers;
    }
}
