using RetailMedia.Insights.Domain.Sketches;

namespace RetailMedia.Insights.Domain.Rollups;

/// <summary>
/// Where a piece of a query is answered from. Each tier is a pre-aggregated table, so no raw events
/// are ever scanned at request time.
/// </summary>
public enum DataTier
{
    /// <summary><c>campaign_minute</c> in Lakebase, kept 48 h, written by the streaming roll-up job. Provisional.</summary>
    Minute,

    /// <summary><c>campaign_hour</c> in Lakebase, kept 35 days, written by the streaming roll-up job. Provisional.</summary>
    Hour,

    /// <summary><c>campaign_day</c> in Lakebase, kept 13 months, written by the nightly reconcile job. Final.</summary>
    Day,

    /// <summary>Delta gold daily aggregates via the Databricks SQL warehouse, 25 months. Final, slower (p99 ~800 ms).</summary>
    Warehouse,
}

/// <summary>
/// One pre-aggregated row: the customers and events of one campaign, metric and time bucket.
/// </summary>
/// <param name="Tier">Which table the row came from.</param>
/// <param name="BucketStartUtc">Start of the bucket (minute, hour, or the start of the retailer-local day) in UTC.</param>
/// <param name="Events">Total events in the bucket (supports CPC billing). Sums are safe here: they are exactly-once.</param>
/// <param name="Sketch">HyperLogLog of customers in the bucket. Present on every tier.</param>
/// <param name="Exact">Exact customer set; only on final day rows.</param>
/// <param name="UpdatedAt">When the row was last written; drives <c>freshnessSeconds</c>.</param>
public sealed record RollupRow(
    DataTier Tier,
    DateTimeOffset BucketStartUtc,
    long Events,
    HyperLogLog Sketch,
    CustomerBitmap? Exact,
    DateTimeOffset UpdatedAt);
