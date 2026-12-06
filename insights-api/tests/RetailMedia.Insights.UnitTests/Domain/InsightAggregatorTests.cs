using RetailMedia.Insights.Domain.Querying;
using RetailMedia.Insights.Domain.Rollups;
using RetailMedia.Insights.Domain.Sketches;

namespace RetailMedia.Insights.UnitTests.Domain;

public class InsightAggregatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 14, 30, 0, TimeSpan.Zero);
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");

    private static RollupRow Row(DataTier tier, DateTimeOffset bucket, ulong[] customers, DateTimeOffset? updated = null, bool exact = false)
    {
        var hll = new HyperLogLog();
        foreach (var c in customers)
        {
            hll.Add(Hash64.Mix(c));
        }

        return new RollupRow(tier, bucket, customers.Length, hll, exact ? CustomerBitmap.From(customers) : null, updated ?? bucket.AddHours(1));
    }

    private static QueryPlan Plan(Accuracy accuracy, Granularity granularity = Granularity.Total) =>
        new([], DataStatus.Mixed, accuracy, TimeSpan.FromSeconds(5), granularity, London, Now.AddDays(-2), Now);

    [Fact]
    public void Unique_customers_are_merged_not_summed()
    {
        var rows = new[]
        {
            Row(DataTier.Hour, Now.AddHours(-2), [1, 2]), // A, B
            Row(DataTier.Hour, Now.AddHours(-1), [2, 3]), // B, C
        };

        var value = InsightAggregator.Aggregate(Plan(Accuracy.Approximate), rows, Now);

        Assert.Equal(3, value.UniqueCustomers); // not 4
        Assert.Equal(4, value.TotalEvents);     // events are sums
    }

    [Fact]
    public void Final_plans_union_exact_bitmaps()
    {
        var rows = new[]
        {
            Row(DataTier.Day, Now.AddDays(-2), [1, 2, 3], exact: true),
            Row(DataTier.Day, Now.AddDays(-1), [3, 4], exact: true),
        };

        var value = InsightAggregator.Aggregate(Plan(Accuracy.Exact), rows, Now);

        Assert.Equal(4, value.UniqueCustomers);
        Assert.Null(value.FreshnessSeconds); // final-only answers have no live freshness
    }

    [Fact]
    public void Freshness_is_the_age_of_the_newest_live_row()
    {
        var rows = new[] { Row(DataTier.Minute, Now.AddMinutes(-1), [1], updated: Now.AddSeconds(-4)) };
        Assert.Equal(4, InsightAggregator.Aggregate(Plan(Accuracy.Approximate), rows, Now).FreshnessSeconds);
    }

    [Fact]
    public void Day_series_groups_hour_rows_into_local_days()
    {
        var day1 = new DateTimeOffset(2026, 12, 3, 0, 0, 0, TimeSpan.Zero);
        var rows = new[]
        {
            Row(DataTier.Hour, day1.AddHours(10), [1, 2]),
            Row(DataTier.Hour, day1.AddHours(11), [2]),
            Row(DataTier.Hour, day1.AddHours(30), [5]),
        };

        var value = InsightAggregator.Aggregate(Plan(Accuracy.Approximate, Granularity.Day), rows, Now);

        Assert.NotNull(value.Series);
        Assert.Collection(value.Series,
            p => { Assert.Equal(day1, p.Start); Assert.Equal(2, p.UniqueCustomers); Assert.Equal(3, p.TotalEvents); },
            p => { Assert.Equal(day1.AddDays(1), p.Start); Assert.Equal(1, p.UniqueCustomers); });
    }
}
