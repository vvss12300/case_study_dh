using System.ComponentModel.DataAnnotations;
using RetailMedia.Insights.Domain.Querying;

namespace RetailMedia.Insights.Application.Insights;

/// <summary>Bound from the <c>Insights</c> configuration section.</summary>
public sealed class InsightsOptions
{
    public const string SectionName = "Insights";

    /// <summary>
    /// How long after its fresh TTL a cached answer is kept as a fallback for when the stores fail
    /// (served with status <c>stale</c>).
    /// </summary>
    public TimeSpan StaleWindow { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Tier retention and limits used by the planner.</summary>
    [Required]
    public RetentionPolicy Retention { get; set; } = new();
}
