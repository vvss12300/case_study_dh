using System.Globalization;
using RetailMedia.Insights.Domain.Common;

namespace RetailMedia.Insights.Application.Insights;

/// <summary>
/// Builds cache keys. The tenant is the first component, so one tenant's entries can never be served to
/// another, and a tenant's keys can be listed or flushed by prefix.
/// </summary>
public static class CacheKey
{
    /// <summary>Key format version: bump when <see cref="InsightResponse"/> changes shape.</summary>
    private const string Version = "v1";

    public static string For(TenantId tenant, Metric metric, CampaignId campaign, InsightQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        return string.Join(':',
            "insights", Version, tenant.Value, campaign.Value, metric.ToString(),
            query.From?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            query.To?.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            query.Granularity.ToString(), query.Mode.ToString(), query.Tz ?? "-");
    }
}
