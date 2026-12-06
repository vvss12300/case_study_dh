using RetailMedia.Insights.Domain.Rollups;

namespace RetailMedia.Insights.Domain.Querying;

/// <summary>Which numbers the caller wants.</summary>
public enum QueryMode
{
    /// <summary>Final numbers where reconciled, live numbers after that (default).</summary>
    Auto,

    /// <summary>Only the live (provisional) part after the last reconciled day - e.g. for ad pacing.</summary>
    Live,

    /// <summary>Only reconciled (final) days - e.g. for billing. The range is cut at the last final day.</summary>
    Final,
}

/// <summary>Shape of the answer.</summary>
public enum Granularity
{
    /// <summary>One number for the whole range.</summary>
    Total,

    /// <summary>One point per UTC hour (only within the 35-day hour-row retention).</summary>
    Hour,

    /// <summary>One point per day in the requested time zone.</summary>
    Day,
}

/// <summary>How trustworthy the number is. Every API answer is labelled.</summary>
public enum DataStatus
{
    /// <summary>From streaming roll-ups, ready in about 5 s, HLL within 1%. May change until T+1.</summary>
    Provisional,

    /// <summary>From the nightly reconcile (late events up to 72 h, bot model applied). Exact. Will not change.</summary>
    Final,

    /// <summary>The range contains both final days and live data.</summary>
    Mixed,

    /// <summary>The data source failed; a recently cached answer is being served instead.</summary>
    Stale,
}

/// <summary>How unique customers were counted.</summary>
public enum Accuracy
{
    /// <summary>Exact distinct count (bitmap union or SQL distinct).</summary>
    Exact,

    /// <summary>HyperLogLog estimate, about 1% standard error.</summary>
    Approximate,
}

/// <summary>Retention of each tier and safety limits. Defaults match the "Data Storage" page of the design.</summary>
public sealed record RetentionPolicy
{
    public TimeSpan MinuteRows { get; init; } = TimeSpan.FromHours(48);
    public TimeSpan HourRows { get; init; } = TimeSpan.FromDays(35);
    public int DayRowMonths { get; init; } = 13;
    public int MaxRangeMonths { get; init; } = 25;
    public int MaxSeriesPoints { get; init; } = 1_000;
    public TimeSpan LiveCacheTtl { get; init; } = TimeSpan.FromSeconds(5);
    public TimeSpan FinalCacheTtl { get; init; } = TimeSpan.FromHours(24);
}

/// <summary>Everything the planner needs. No I/O: the caller looks these values up first.</summary>
/// <param name="From">First day, inclusive, in <paramref name="TimeZone"/>.</param>
/// <param name="To">Last day, inclusive, in <paramref name="TimeZone"/>.</param>
/// <param name="Mode">auto, live or final.</param>
/// <param name="Granularity">total, hour or day.</param>
/// <param name="TimeZone">Time zone the dates are expressed in (defaults to the retailer's).</param>
/// <param name="TenantTimeZone">Retailer time zone: final day rows are cut at its midnight.</param>
/// <param name="LastFinalDay">F - the last day the nightly job reconciled, in the retailer's time zone.</param>
/// <param name="Now">Current time.</param>
public sealed record PlanRequest(
    DateOnly From,
    DateOnly To,
    QueryMode Mode,
    Granularity Granularity,
    TimeZoneInfo TimeZone,
    TimeZoneInfo TenantTimeZone,
    DateOnly LastFinalDay,
    DateTimeOffset Now);

/// <summary>One contiguous slice of the query answered by one tier. <c>[FromUtc, ToUtc)</c>.</summary>
/// <param name="Tier">Table to read.</param>
/// <param name="FromUtc">Inclusive start.</param>
/// <param name="ToUtc">Exclusive end.</param>
/// <param name="FromDay">For day and warehouse tiers: first retailer-local day.</param>
/// <param name="ToDay">For day and warehouse tiers: last retailer-local day (inclusive).</param>
public sealed record PlanSegment(DataTier Tier, DateTimeOffset FromUtc, DateTimeOffset ToUtc, DateOnly? FromDay = null, DateOnly? ToDay = null);

/// <summary>The planner's output: which tiers to read and how to label the answer.</summary>
/// <param name="Segments">Non-overlapping slices covering the window, oldest first.</param>
/// <param name="Status">provisional, final or mixed.</param>
/// <param name="Accuracy">Exact (bitmaps/SQL) or approximate (HLL).</param>
/// <param name="CacheTtl">5 s when any live data is involved, 24 h for final-only answers.</param>
/// <param name="Granularity">Requested granularity.</param>
/// <param name="TimeZone">Time zone for day buckets.</param>
/// <param name="WindowStartUtc">Effective start after clamping.</param>
/// <param name="WindowEndUtc">Effective end after clamping (never after now).</param>
public sealed record QueryPlan(
    IReadOnlyList<PlanSegment> Segments,
    DataStatus Status,
    Accuracy Accuracy,
    TimeSpan CacheTtl,
    Granularity Granularity,
    TimeZoneInfo TimeZone,
    DateTimeOffset WindowStartUtc,
    DateTimeOffset WindowEndUtc)
{
    /// <summary>True when the whole answer comes from the SQL warehouse.</summary>
    public bool IsArchive => Segments is [{ Tier: DataTier.Warehouse }];
}

/// <summary>A request the planner cannot answer as asked. Mapped to HTTP 400 with <see cref="Code"/>.</summary>
public sealed class InvalidQueryException(string code, string message) : Exception(message)
{
    /// <summary>Stable, machine-readable error code, e.g. <c>RANGE_TOO_LONG</c>.</summary>
    public string Code { get; } = code;
}
