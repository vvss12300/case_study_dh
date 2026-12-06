using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace RetailMedia.Insights.Application.Insights;

/// <summary>
/// Spans and metrics for the insights use case, using only BCL types so the Application layer does not
/// depend on OpenTelemetry. The host exports them (OTLP -> Prometheus/Tempo -> Grafana).
/// Backs the dashboard signal "cache hit ratio" and the stale-serving alert.
/// </summary>
public sealed class InsightsTelemetry : IDisposable
{
    public const string SourceName = "RetailMedia.Insights";

    private readonly Meter _meter;
    private readonly Counter<long> _cache;

    public ActivitySource ActivitySource { get; } = new(SourceName);

    public InsightsTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        _meter = meterFactory.Create(SourceName);
        _cache = _meter.CreateCounter<long>("insights.cache.requests", "{request}", "Cache lookups by result: hit, miss, stale.");
    }

    /// <summary>Records a cache outcome: <c>hit</c>, <c>miss</c> or <c>stale</c>.</summary>
    public void CacheResult(string result) => _cache.Add(1, new KeyValuePair<string, object?>("result", result));

    public void Dispose()
    {
        ActivitySource.Dispose();
        _meter.Dispose();
    }
}
