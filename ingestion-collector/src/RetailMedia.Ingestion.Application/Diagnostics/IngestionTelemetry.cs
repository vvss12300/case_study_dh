using System.Diagnostics;
using System.Diagnostics.Metrics;
using RetailMedia.Ingestion.Domain.Events;

namespace RetailMedia.Ingestion.Application.Diagnostics;

/// <summary>
/// Traces and metrics emitted by the ingestion use case.
/// </summary>
/// <remarks>
/// Uses only BCL types (<see cref="ActivitySource"/>, <see cref="Meter"/>), so the Application
/// layer does not depend on OpenTelemetry; the API host subscribes to these names and exports
/// them over OTLP to the OpenTelemetry Collector -> Prometheus / Tempo -> Grafana.
/// These back the alerts in the design: ack latency p99 &gt; 50 ms, 5xx rate, any spooling.
/// </remarks>
public sealed class IngestionTelemetry : IDisposable
{
    /// <summary>Name used for both the ActivitySource and the Meter.</summary>
    public const string SourceName = "RetailMedia.Ingestion";

    private readonly Meter _meter;
    private readonly Counter<long> _accepted;
    private readonly Counter<long> _rejected;
    private readonly Counter<long> _spooled;
    private readonly Histogram<double> _publishMs;

    /// <summary>Activity source for spans around the ingest use case.</summary>
    public ActivitySource ActivitySource { get; } = new(SourceName);

    public IngestionTelemetry(IMeterFactory meterFactory)
    {
        _meter = meterFactory.Create(SourceName);
        _accepted = _meter.CreateCounter<long>("ingest.events.accepted", "{event}", "Events acknowledged by Kafka.");
        _rejected = _meter.CreateCounter<long>("ingest.events.rejected", "{event}", "Events rejected by validation.");
        _spooled = _meter.CreateCounter<long>("ingest.events.spooled", "{event}", "Events written to the local spool because Kafka was unavailable.");
        _publishMs = _meter.CreateHistogram<double>("ingest.publish.duration", "ms", "Time until Kafka acknowledged the whole batch.");
    }

    public void Accepted(string tenant, int count) => _accepted.Add(count, new KeyValuePair<string, object?>("tenant_id", tenant));

    public void Rejected(string tenant, RejectionReason reason) =>
        _rejected.Add(1, new("tenant_id", tenant), new("reason", reason.ToString()));

    public void Spooled(string tenant, int count) => _spooled.Add(count, new KeyValuePair<string, object?>("tenant_id", tenant));

    public void PublishDuration(double milliseconds, bool success) =>
        _publishMs.Record(milliseconds, new KeyValuePair<string, object?>("success", success));

    /// <inheritdoc />
    public void Dispose()
    {
        ActivitySource.Dispose();
        _meter.Dispose();
    }
}
