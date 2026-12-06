using RetailMedia.Insights.Application.Insights;
using RetailMedia.Insights.Domain.Common;
using RetailMedia.Insights.Domain.Querying;
using RetailMedia.Insights.Domain.Rollups;

namespace RetailMedia.Insights.Application.Abstractions;

// -----------------------------------------------------------------------------
// Ports: what the use case needs from the outside world. Infrastructure provides
// adapters (Lakebase, Databricks SQL warehouse, Redis, in-memory demo data).
// "Moving from Lakebase to ClickHouse changes one adapter, not the business logic."
// -----------------------------------------------------------------------------

/// <summary>Abstracts the clock so time-dependent rules are unit testable.</summary>
public interface IClock
{
    DateTimeOffset UtcNow { get; }
}

/// <summary>Campaign ownership lookups (the tenant check before any data is read).</summary>
public interface ICampaigns
{
    /// <summary>True if <paramref name="campaign"/> exists and belongs to <paramref name="tenant"/>.</summary>
    Task<bool> OwnedByAsync(TenantId tenant, CampaignId campaign, CancellationToken cancellationToken);
}

/// <summary>Per-tenant settings the planner needs.</summary>
/// <param name="TimeZone">Retailer time zone (day boundaries, default for <c>tz</c>).</param>
/// <param name="LastFinalDay">F: last day reconciled by the nightly job, in the retailer's time zone.</param>
public sealed record TenantSettings(TimeZoneInfo TimeZone, DateOnly LastFinalDay);

/// <summary>Reads tenant configuration and reconcile status (Lakebase <c>tenant_config</c> / <c>reconcile_status</c>).</summary>
public interface ITenantSettingsProvider
{
    /// <exception cref="KeyNotFoundException">Unknown tenant.</exception>
    Task<TenantSettings> GetAsync(TenantId tenant, CancellationToken cancellationToken);
}

/// <summary>Exact answer computed by the SQL warehouse for archived ranges.</summary>
/// <param name="UniqueCustomers">Exact distinct customers over the range.</param>
/// <param name="TotalEvents">Event total.</param>
/// <param name="Series">Per-day points when requested.</param>
public sealed record ArchiveResult(long UniqueCustomers, long TotalEvents, IReadOnlyList<SeriesPoint>? Series);

/// <summary>
/// One interface for all stores (the "Repository" box in the design). The adapter decides whether a
/// segment is served by Lakebase or the SQL warehouse.
/// </summary>
public interface IInsightRepository
{
    /// <summary>Reads the pre-aggregated rows of one plan segment (minute, hour or day tier).</summary>
    /// <exception cref="DataSourceUnavailableException">The store failed after retries.</exception>
    Task<IReadOnlyList<RollupRow>> GetRollupsAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, CancellationToken cancellationToken);

    /// <summary>Exact distinct count over an archived range (warehouse tier).</summary>
    /// <exception cref="DataSourceUnavailableException">The store failed after retries.</exception>
    Task<ArchiveResult> CountExactAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, Granularity granularity, CancellationToken cancellationToken);
}

/// <summary>A cached answer plus when it stops being fresh.</summary>
/// <param name="Value">The response.</param>
/// <param name="FreshUntil">Until then it is served as-is; after that only as a <c>stale</c> fallback.</param>
public sealed record CacheEntry(InsightResponse Value, DateTimeOffset FreshUntil);

/// <summary>Shared response cache (ElastiCache Redis in production).</summary>
public interface IInsightCache
{
    Task<CacheEntry?> GetAsync(string key, CancellationToken cancellationToken);

    /// <param name="key">Cache key from <see cref="CacheKey"/>.</param>
    /// <param name="entry">Value and freshness deadline.</param>
    /// <param name="timeToLive">How long the store keeps it at all (fresh TTL + stale window).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    Task SetAsync(string key, CacheEntry entry, TimeSpan timeToLive, CancellationToken cancellationToken);
}

/// <summary>A data store failed after timeouts and retries. Mapped to a stale answer or HTTP 503.</summary>
public sealed class DataSourceUnavailableException(string message, Exception? inner = null) : Exception(message, inner);
