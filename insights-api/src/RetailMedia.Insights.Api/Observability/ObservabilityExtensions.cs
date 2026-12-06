using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;
using RetailMedia.Insights.Application.Insights;

namespace RetailMedia.Insights.Api.Observability;

/// <summary>
/// Logging, tracing and metrics setup, following the "Logging and Monitoring" page of the design.
/// </summary>
public static class ObservabilityExtensions
{
    /// <summary>
    /// <list type="bullet">
    /// <item><b>Logs</b>: structured JSON to stdout with scopes (tenant_id, trace_id); the node's
    /// OpenTelemetry Collector ships them to Loki and strips anything that looks like PII.</item>
    /// <item><b>Traces</b>: ASP.NET Core + the use case's ActivitySource, exported over OTLP to Tempo.</item>
    /// <item><b>Metrics</b>: request latency, runtime metrics and the ingest counters, exported over OTLP
    /// to Prometheus. Alert: SLO burn on p99 150 ms and 99.9% availability; cache hit ratio.</item>
    /// </list>
    /// The OTLP exporter is enabled only when <c>OTEL_EXPORTER_OTLP_ENDPOINT</c> is set, so local runs stay quiet.
    /// </summary>
    public static WebApplicationBuilder AddObservability(this WebApplicationBuilder builder)
    {
        builder.Logging.ClearProviders();
        builder.Logging.AddJsonConsole(o =>
        {
            o.IncludeScopes = true;
            o.UseUtcTimestamp = true;
            o.TimestampFormat = "yyyy-MM-ddTHH:mm:ss.fffZ";
        });
        builder.Logging.Configure(o => o.ActivityTrackingOptions =
            ActivityTrackingOptions.TraceId | ActivityTrackingOptions.SpanId);

        var exportOtlp = !string.IsNullOrEmpty(builder.Configuration["OTEL_EXPORTER_OTLP_ENDPOINT"]);
        var otel = builder.Services.AddOpenTelemetry()
            .ConfigureResource(r => r.AddService(
                serviceName: "insights-api",
                serviceVersion: typeof(ObservabilityExtensions).Assembly.GetName().Version?.ToString()))
            .WithTracing(t =>
            {
                t.AddAspNetCoreInstrumentation(o => o.Filter = ctx => !ctx.Request.Path.StartsWithSegments("/health"));
                t.AddHttpClientInstrumentation(); // calls to the Databricks SQL warehouse
                t.AddSource(InsightsTelemetry.SourceName);
                if (exportOtlp)
                {
                    t.AddOtlpExporter();
                }
            })
            .WithMetrics(m =>
            {
                m.AddAspNetCoreInstrumentation();
                m.AddRuntimeInstrumentation();
                m.AddMeter(InsightsTelemetry.SourceName);
                if (exportOtlp)
                {
                    m.AddOtlpExporter();
                }
            });

        return builder;
    }
}
