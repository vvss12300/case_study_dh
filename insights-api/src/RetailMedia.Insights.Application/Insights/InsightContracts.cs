using System.ComponentModel.DataAnnotations;
using RetailMedia.Insights.Domain.Common;
using RetailMedia.Insights.Domain.Querying;

namespace RetailMedia.Insights.Application.Insights;

/// <summary>
/// Query-string parameters shared by the three endpoints.
/// </summary>
/// <remarks>Model validation rejects obviously bad input early; range rules live in the planner.</remarks>
public sealed class InsightQuery
{
    /// <summary>First day (inclusive), ISO date, e.g. 2026-11-01.</summary>
    [Required]
    public DateOnly? From { get; init; }

    /// <summary>Last day (inclusive), ISO date. Up to 25 months back.</summary>
    [Required]
    public DateOnly? To { get; init; }

    /// <summary><c>total</c> (default), <c>hour</c> or <c>day</c>.</summary>
    public Granularity Granularity { get; init; } = Granularity.Total;

    /// <summary><c>auto</c> (default), <c>live</c> or <c>final</c>.</summary>
    public QueryMode Mode { get; init; } = QueryMode.Auto;

    /// <summary>IANA time zone, e.g. <c>Europe/London</c>. Defaults to the retailer's time zone.</summary>
    [StringLength(64)]
    public string? Tz { get; init; }
}

/// <summary>
/// The answer. <c>uniqueCustomers</c> answers the question; <c>totalEvents</c> supports CPC billing;
/// <c>status</c>, <c>freshnessSeconds</c> and <c>accuracy</c> say how far to trust it.
/// </summary>
public sealed record InsightResponse
{
    public required string CampaignId { get; init; }
    public required Metric Metric { get; init; }
    public required DateOnly From { get; init; }
    public required DateOnly To { get; init; }
    public required string TimeZone { get; init; }
    public required Granularity Granularity { get; init; }
    public required long UniqueCustomers { get; init; }
    public required long TotalEvents { get; init; }

    /// <summary><c>provisional</c>, <c>final</c>, <c>mixed</c> or <c>stale</c>.</summary>
    public required DataStatus Status { get; init; }

    /// <summary>Seconds since the newest live row was written; <c>null</c> when the answer is final-only.</summary>
    public int? FreshnessSeconds { get; init; }

    /// <summary><c>exact</c> or <c>hll, within 1%</c>.</summary>
    public required string Accuracy { get; init; }

    /// <summary>Points when granularity is <c>hour</c> or <c>day</c>.</summary>
    public IReadOnlyList<SeriesPoint>? Series { get; init; }

    /// <summary>When this answer was computed (it may be served from cache afterwards).</summary>
    public required DateTimeOffset GeneratedAt { get; init; }
}
