using RetailMedia.Insights.Domain.Rollups;
using RetailMedia.Insights.Domain.Sketches;

namespace RetailMedia.Insights.Domain.Querying;

/// <summary>One point of a time series.</summary>
/// <param name="Start">Bucket start (UTC instant of the local day start, or the UTC hour).</param>
/// <param name="UniqueCustomers">Distinct customers in the bucket.</param>
/// <param name="TotalEvents">Events in the bucket.</param>
public sealed record SeriesPoint(DateTimeOffset Start, long UniqueCustomers, long TotalEvents);

/// <summary>The computed numbers, before they are labelled and shaped for HTTP.</summary>
/// <param name="UniqueCustomers">Distinct customers across the whole window - the answer to the question.</param>
/// <param name="TotalEvents">Event total across the window (supports CPC billing).</param>
/// <param name="FreshnessSeconds">Age of the newest live row; <c>null</c> for final-only answers.</param>
/// <param name="Series">Points when granularity is hour or day; otherwise <c>null</c>.</param>
public sealed record InsightValue(long UniqueCustomers, long TotalEvents, int? FreshnessSeconds, IReadOnlyList<SeriesPoint>? Series);

/// <summary>
/// Merges pre-aggregated rows into the final numbers ("merge sketches; set status and freshness").
/// </summary>
/// <remarks>
/// Unique customers are never summed across buckets - they are merged: exact bitmaps are unioned when
/// the plan is final; otherwise HyperLogLog sketches are merged (every tier, including day rows, keeps
/// one). Event totals are plain sums because each event belongs to exactly one bucket.
/// </remarks>
public static class InsightAggregator
{
    /// <summary>Aggregates <paramref name="rows"/> according to <paramref name="plan"/>.</summary>
    public static InsightValue Aggregate(QueryPlan plan, IReadOnlyCollection<RollupRow> rows, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(rows);

        var (uniques, events) = Merge(rows, plan.Accuracy);

        IReadOnlyList<SeriesPoint>? series = null;
        if (plan.Granularity != Granularity.Total)
        {
            series = rows
                .GroupBy(row => BucketOf(row.BucketStartUtc, plan))
                .OrderBy(g => g.Key)
                .Select(g =>
                {
                    var (u, e) = Merge(g.ToList(), plan.Accuracy);
                    return new SeriesPoint(g.Key, u, e);
                })
                .ToList();
        }

        return new InsightValue(uniques, events, Freshness(rows, now), series);
    }

    private static (long Uniques, long Events) Merge(IReadOnlyCollection<RollupRow> rows, Accuracy accuracy)
    {
        var events = rows.Sum(r => r.Events);
        if (rows.Count == 0)
        {
            return (0, 0);
        }

        if (accuracy == Accuracy.Exact && rows.All(r => r.Exact is not null))
        {
            return (CustomerBitmap.Union(rows.Select(r => r.Exact!)).Count, events);
        }

        var precision = rows.First().Sketch.Precision;
        return (HyperLogLog.Union(rows.Select(r => r.Sketch), precision).Estimate(), events);
    }

    /// <summary>Age of the newest provisional row; final rows do not have a meaningful freshness.</summary>
    private static int? Freshness(IEnumerable<RollupRow> rows, DateTimeOffset now)
    {
        var newestLive = rows.Where(r => r.Tier is DataTier.Minute or DataTier.Hour)
            .Select(r => (DateTimeOffset?)r.UpdatedAt)
            .Max();

        return newestLive is { } t ? Math.Max(0, (int)Math.Round((now - t).TotalSeconds)) : null;
    }

    private static DateTimeOffset BucketOf(DateTimeOffset instant, QueryPlan plan) => plan.Granularity switch
    {
        Granularity.Hour => new DateTimeOffset(instant.UtcDateTime.Ticks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, TimeSpan.Zero),
        Granularity.Day => QueryPlanner.StartOfDay(QueryPlanner.LocalDate(instant, plan.TimeZone), plan.TimeZone),
        _ => plan.WindowStartUtc,
    };
}
