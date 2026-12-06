using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using RetailMedia.Insights.Application.Abstractions;
using RetailMedia.Insights.Application.Common;
using RetailMedia.Insights.Domain.Common;
using RetailMedia.Insights.Domain.Querying;

namespace RetailMedia.Insights.Application.Insights;

/// <summary>The use case behind <c>GET /v1/ad/{campaignId}/{metric}</c>.</summary>
public interface IInsightService
{
    /// <summary>
    /// Returns unique customers (and events) for one campaign and metric, or <c>null</c> when the campaign
    /// does not exist <b>or belongs to another tenant</b> (both become 404, so ids cannot be probed).
    /// </summary>
    /// <exception cref="InvalidQueryException">The range or parameters cannot be answered (HTTP 400).</exception>
    /// <exception cref="DataSourceUnavailableException">Stores are down and nothing is cached (HTTP 503).</exception>
    Task<InsightResponse?> UniqueCustomersAsync(TenantId tenant, Metric metric, CampaignId campaign, InsightQuery query, CancellationToken cancellationToken);
}

/// <summary>
/// Orchestrates one insight request: tenant check, cache, plan, read, merge, label, cache.
/// </summary>
/// <remarks>
/// <para>This follows the controller/service code on the "Insights API" page of the design, with the
/// "built into the service" behaviours made concrete:</para>
/// <list type="bullet">
/// <item><b>Tenant from the token</b> - the tenant id is passed in by the API from JWT claims; Lakebase
/// row-level security is the second check.</item>
/// <item><b>404, not 403</b> - see <see cref="UniqueCustomersAsync"/>.</item>
/// <item><b>Fails soft</b> - if the stores fail, a recently cached answer is served with status <c>stale</c>.</item>
/// <item><b>Request coalescing</b> - identical concurrent misses share one query (<see cref="SingleFlight{T}"/>).</item>
/// <item><b>Observable</b> - cache hit/miss/stale counters and a span per call (<see cref="InsightsTelemetry"/>).</item>
/// </list>
/// </remarks>
public sealed partial class InsightService(
    ICampaigns campaigns,
    ITenantSettingsProvider tenantSettings,
    IInsightCache cache,
    IQueryPlanner planner,
    IInsightRepository repository,
    IClock clock,
    SingleFlight<InsightResponse> singleFlight,
    InsightsTelemetry telemetry,
    IOptions<InsightsOptions> options,
    ILogger<InsightService> logger) : IInsightService
{
    /// <inheritdoc />
    public async Task<InsightResponse?> UniqueCustomersAsync(
        TenantId tenant, Metric metric, CampaignId campaign, InsightQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        using var activity = telemetry.ActivitySource.StartActivity("insights.unique_customers");
        activity?.SetTag("tenant_id", tenant.Value);
        activity?.SetTag("campaign_id", campaign.Value);
        activity?.SetTag("metric", metric.ToString());

        if (!await campaigns.OwnedByAsync(tenant, campaign, cancellationToken))
        {
            return null; // 404, not 403: another tenant's campaign looks exactly like a missing one
        }

        var key = CacheKey.For(tenant, metric, campaign, query);
        var cached = await TryGetCachedAsync(key, cancellationToken);
        if (cached is not null && cached.FreshUntil > clock.UtcNow)
        {
            telemetry.CacheResult("hit");
            return cached.Value;
        }

        telemetry.CacheResult("miss");
        try
        {
            return await singleFlight.RunAsync(key, () => ComputeAndCacheAsync(key, tenant, metric, campaign, query), cancellationToken);
        }
        catch (DataSourceUnavailableException ex) when (cached is not null)
        {
            telemetry.CacheResult("stale");
            LogServingStale(ex, tenant.Value, campaign.Value);
            return cached.Value with { Status = DataStatus.Stale };
        }
    }

    private async Task<InsightResponse> ComputeAndCacheAsync(string key, TenantId tenant, Metric metric, CampaignId campaign, InsightQuery query)
    {
        // Deliberately not bound to a caller's token: other callers may be waiting on this result.
        // Store calls are bounded by the repository's own timeouts instead.
        var ct = CancellationToken.None;
        var now = clock.UtcNow;

        var settings = await tenantSettings.GetAsync(tenant, ct);
        var zone = ResolveTimeZone(query.Tz, settings.TimeZone);

        var plan = planner.Plan(new PlanRequest(
            query.From!.Value, query.To!.Value, query.Mode, query.Granularity, zone, settings.TimeZone, settings.LastFinalDay, now));

        InsightValue value;
        if (plan.IsArchive)
        {
            var archive = await repository.CountExactAsync(tenant, metric, campaign, plan.Segments[0], plan.Granularity, ct);
            value = new InsightValue(archive.UniqueCustomers, archive.TotalEvents, null, archive.Series);
        }
        else
        {
            // Segments are independent key-range scans: run them in parallel.
            var reads = plan.Segments.Select(s => repository.GetRollupsAsync(tenant, metric, campaign, s, ct));
            var rows = (await Task.WhenAll(reads)).SelectMany(r => r).ToList();
            value = InsightAggregator.Aggregate(plan, rows, now);
        }

        var response = new InsightResponse
        {
            CampaignId = campaign.Value,
            Metric = metric,
            From = query.From.Value,
            To = query.To.Value,
            TimeZone = zone.Id,
            Granularity = plan.Granularity,
            UniqueCustomers = value.UniqueCustomers,
            TotalEvents = value.TotalEvents,
            Status = plan.Status,
            FreshnessSeconds = value.FreshnessSeconds,
            Accuracy = plan.Accuracy == Accuracy.Exact ? "exact" : "hll, within 1%",
            Series = value.Series,
            GeneratedAt = now,
        };

        await TrySetCachedAsync(key, new CacheEntry(response, now + plan.CacheTtl), plan.CacheTtl + options.Value.StaleWindow);
        return response;
    }

    private static TimeZoneInfo ResolveTimeZone(string? tz, TimeZoneInfo tenantZone)
    {
        if (string.IsNullOrWhiteSpace(tz))
        {
            return tenantZone;
        }

        return TimeZoneInfo.TryFindSystemTimeZoneById(tz, out var zone)
            ? zone
            : throw new InvalidQueryException("INVALID_TIMEZONE", $"Unknown time zone '{tz}'. Use an IANA id such as Europe/London.");
    }

    // The cache is an optimisation: if Redis is down we answer from the stores rather than fail.
    private async Task<CacheEntry?> TryGetCachedAsync(string key, CancellationToken ct)
    {
        try
        {
            return await cache.GetAsync(key, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCacheError(ex, "read");
            return null;
        }
    }

    private async Task TrySetCachedAsync(string key, CacheEntry entry, TimeSpan ttl)
    {
        try
        {
            await cache.SetAsync(key, entry, ttl, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            LogCacheError(ex, "write");
        }
    }

    [LoggerMessage(EventId = 3001, Level = LogLevel.Warning, Message = "Stores unavailable; serving stale answer for {TenantId}/{CampaignId}")]
    private partial void LogServingStale(Exception ex, string tenantId, string campaignId);

    [LoggerMessage(EventId = 3002, Level = LogLevel.Warning, Message = "Cache {Operation} failed; continuing without cache")]
    private partial void LogCacheError(Exception ex, string operation);
}
