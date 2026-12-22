using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Http;
using OpenTelemetry;
using ParquetService.Api;

namespace ParquetService.Tests;

public sealed class TelemetryTests
{
    private const string Trace = "0123456789abcdef0123456789abcdef";
    private const string Parent = $"00-{Trace}-0000000000000001-00";

    [Theory]
    [InlineData("POST", "/v1/conversions", "POST /v1/conversions")]
    [InlineData("GET", "/v1/conversions", "GET /v1/conversions")]
    [InlineData("GET", "/v1/conversions/123", "GET")]
    [InlineData("GET", "/docs", "GET")]
    [InlineData("GET", "/healthz", "GET")]
    [InlineData("POST", "/v1/conversions/", "POST")]
    public void SpanNames(string method, string path, string expected) =>
        Assert.Equal(expected, Endpoints.SpanName(method, path));

    [Fact]
    public async Task Propagation()
    {
        using var provider = Telemetry.Start("api");
        using var host = new Activity("hosting").Start();
        var line = JsonElement.Parse(Log.Line("test", "ERROR", "Library diagnostic"));
        Assert.Equal(["ts", "level", "logger", "msg", "trace_id", "span_id", "job_id", "client_id", "correlation_id"],
            line.EnumerateObject().Select(p => p.Name));
        Assert.Equal(new string('0', 32), line.GetProperty("trace_id").GetString());
        Assert.Equal(new string('0', 16), line.GetProperty("span_id").GetString());
        Assert.Equal(new Dictionary<string, string>
        {
            ["traceparent"] = Parent,
            ["tracestate"] = "vendor=old",
            ["x-correlation-id"] = "test"
        }, Jobs.DispatchHeaders("test", Parent, "vendor=old"));

        var request = new HeaderDictionary
        {
            ["Traceparent"] = new[] { Parent, "bad" },
            ["Tracestate"] = new[] { "vendor=abc", "vendor=ignored" }
        };
        var context = Telemetry.Extract(request);
        Assert.True(context.IsRemote);
        Assert.Equal("vendor=abc", context.TraceState);
        Assert.Equal(context, Telemetry.Extract(new Dictionary<string, object?>
        {
            ["traceparent"] = Encoding.UTF8.GetBytes(Parent),
            ["tracestate"] = "vendor=abc"u8.ToArray()
        }));
        await Telemetry.SpanAsync("convert", ActivityKind.Consumer, context, new("test"), () =>
        {
            Baggage.SetBaggage("private", "value");
            var headers = Jobs.DispatchHeaders("test", "old", "vendor=old");
            var span = Telemetry.Current!;
            Assert.NotEqual(context.SpanId, span.SpanId);
            Assert.Equal(new Dictionary<string, string>
            {
                ["traceparent"] = $"00-{Trace}-{span.SpanId}-00",
                ["tracestate"] = "vendor=abc",
                ["x-correlation-id"] = "test"
            }, headers);
            return Task.CompletedTask;
        });
        request["traceparent"] = "invalid";
        await Telemetry.SpanAsync("GET", ActivityKind.Server, Telemetry.Extract(request), new("test"), () =>
        {
            Assert.Null(Telemetry.Current!.ParentId);
            Assert.NotEqual(host.TraceId, Telemetry.Current.TraceId);
            Assert.Equal("traceparent", Assert.Single(Telemetry.Headers()).Key);
            return Task.CompletedTask;
        });
        Assert.Same(host, Activity.Current);
    }

    [Fact]
    public async Task UnexpectedError()
    {
        using var provider = Telemetry.Start("api");
        var ctx = new DefaultHttpContext();
        ctx.Request.Method = "GET";
        ctx.Request.Path = Endpoints.Base;
        Activity? span = null;
        await Endpoints.ObserveAsync(ctx, request =>
        {
            span = Telemetry.Current;
            Log.For(request).ClientId = "test";
            throw new InvalidOperationException();
        });
        Assert.Equal(500, ctx.Response.StatusCode);
        Assert.NotNull(span);
        Assert.Equal(ActivityStatusCode.Error, span.Status);
        Assert.Null(span.StatusDescription);
        Assert.Empty(span.Events);
        Assert.Equal("", span.GetTagItem("job_id"));
        Assert.Equal("test", span.GetTagItem("client_id"));
        Assert.Null(Telemetry.Current);
    }

    [Fact]
    public void Instruments()
    {
        using var listener = new MeterListener();
        Dictionary<string, (Type, string)> observed = [];
        listener.InstrumentPublished = (instrument, owner) =>
        {
            if (instrument.Meter.Name == "parquet_service.telemetry") owner.EnableMeasurementEvents(instrument);
        };
        void Record<T>(Instrument instrument, T value, ReadOnlySpan<KeyValuePair<string, object?>> tags, object? state)
        {
            Assert.Null(instrument.Unit);
            Assert.Null(instrument.Description);
            foreach (var tag in tags) Assert.IsType<string>(tag.Value);
            observed.Add(instrument.Name, (instrument.GetType(), string.Join(',', tags.ToArray().Select(t => t.Key))));
        }
        listener.SetMeasurementEventCallback<long>(Record);
        listener.SetMeasurementEventCallback<double>(Record);
        listener.Start();
        Telemetry.Claimed(TimeSpan.Zero, "csv");
        Telemetry.Finished(TimeSpan.Zero, "csv", "failed");
        Telemetry.Input(1, "csv");
        Telemetry.Failed("csv_field_count");
        Telemetry.Dead.Record(0);
        Telemetry.Count(0, "QUEUED");
        Telemetry.Queued.Record(0);
        Telemetry.Unsent.Record(0);
        Assert.Equal(new Dictionary<string, (Type, string)>
        {
            ["parquet_queue_wait_seconds"] = (typeof(Histogram<double>), "format"),
            ["parquet_conversion_seconds"] = (typeof(Histogram<double>), "format,outcome"),
            ["parquet_input_bytes"] = (typeof(Histogram<long>), "format"),
            ["parquet_failures_total"] = (typeof(Counter<long>), "code"),
            ["parquet_dead_letters"] = (typeof(Gauge<long>), ""),
            ["parquet_jobs"] = (typeof(Gauge<long>), "state"),
            ["parquet_oldest_queued_job_seconds"] = (typeof(Gauge<double>), ""),
            ["parquet_outbox_oldest_unsent_seconds"] = (typeof(Gauge<double>), "")
        }, observed);
    }
}
