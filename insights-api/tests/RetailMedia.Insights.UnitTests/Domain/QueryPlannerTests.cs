using RetailMedia.Insights.Domain.Querying;
using RetailMedia.Insights.Domain.Rollups;

namespace RetailMedia.Insights.UnitTests.Domain;

/// <summary>
/// The planner is pure, so every rule from the "Which data answers which range" table, time zones and
/// daylight saving can be tested without any database.
/// </summary>
public class QueryPlannerTests
{
    private static readonly TimeZoneInfo London = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
    private static readonly TimeZoneInfo Kolkata = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
    private static readonly TimeZoneInfo NewYork = TimeZoneInfo.FindSystemTimeZoneById("America/New_York");

    // The worked example from the design: called 5 Dec 2026, 14:30; F (last reconciled day) = 4 Dec.
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 14, 30, 0, TimeSpan.Zero);
    private static readonly DateOnly F = new(2026, 12, 4);

    private readonly QueryPlanner _planner = new(new RetentionPolicy());

    private QueryPlan Plan(
        string from, string to, QueryMode mode = QueryMode.Auto, Granularity granularity = Granularity.Total,
        TimeZoneInfo? zone = null, TimeZoneInfo? tenantZone = null, DateOnly? lastFinal = null, DateTimeOffset? now = null) =>
        _planner.Plan(new PlanRequest(
            DateOnly.Parse(from), DateOnly.Parse(to), mode, granularity,
            zone ?? tenantZone ?? London, tenantZone ?? London, lastFinal ?? F, now ?? Now));

    private static DateTimeOffset Utc(string s) => DateTimeOffset.Parse(s + "Z");

    [Fact]
    public void Worked_example_crossing_F_reads_day_hour_and_minute_rows_and_is_mixed()
    {
        var plan = Plan("2026-11-01", "2026-12-05");

        Assert.Equal(DataStatus.Mixed, plan.Status);
        Assert.Equal(Accuracy.Approximate, plan.Accuracy);
        Assert.Equal(TimeSpan.FromSeconds(5), plan.CacheTtl);
        Assert.Collection(plan.Segments,
            s => Assert.Equal(new PlanSegment(DataTier.Day, Utc("2026-11-01T00:00:00"), Utc("2026-12-05T00:00:00"), new DateOnly(2026, 11, 1), F), s),
            s => Assert.Equal(new PlanSegment(DataTier.Hour, Utc("2026-12-05T00:00:00"), Utc("2026-12-05T14:00:00")), s),
            s => Assert.Equal(new PlanSegment(DataTier.Minute, Utc("2026-12-05T14:00:00"), Utc("2026-12-05T14:30:00")), s));
    }

    [Fact]
    public void Range_fully_before_F_is_final_and_exact_with_a_long_cache()
    {
        var plan = Plan("2026-11-01", "2026-11-30");

        Assert.Equal(DataStatus.Final, plan.Status);
        Assert.Equal(Accuracy.Exact, plan.Accuracy);
        Assert.Equal(TimeSpan.FromHours(24), plan.CacheTtl);
        Assert.Equal(DataTier.Day, Assert.Single(plan.Segments).Tier);
    }

    [Fact]
    public void Today_only_is_provisional()
    {
        var plan = Plan("2026-12-05", "2026-12-05");

        Assert.Equal(DataStatus.Provisional, plan.Status);
        Assert.DoesNotContain(plan.Segments, s => s.Tier == DataTier.Day);
        Assert.Equal(Now, plan.WindowEndUtc); // never reads the future
    }

    [Fact]
    public void Final_mode_cuts_the_range_at_F()
    {
        var plan = Plan("2026-11-01", "2026-12-05", mode: QueryMode.Final);

        Assert.Equal(DataStatus.Final, plan.Status);
        Assert.Equal(Utc("2026-12-05T00:00:00"), plan.WindowEndUtc);
        Assert.Throws<InvalidQueryException>(() => Plan("2026-12-05", "2026-12-05", mode: QueryMode.Final));
    }

    [Fact]
    public void Live_mode_keeps_only_the_part_after_F()
    {
        var plan = Plan("2026-11-01", "2026-12-05", mode: QueryMode.Live);

        Assert.Equal(DataStatus.Provisional, plan.Status);
        Assert.Equal(Utc("2026-12-05T00:00:00"), plan.WindowStartUtc);
        var ex = Assert.Throws<InvalidQueryException>(() => Plan("2026-11-01", "2026-11-30", mode: QueryMode.Live));
        Assert.Equal("NO_LIVE_DATA", ex.Code);
    }

    [Fact]
    public void Ranges_older_than_13_months_go_to_the_sql_warehouse()
    {
        var plan = Plan("2025-06-01", "2025-08-31");

        var segment = Assert.Single(plan.Segments);
        Assert.Equal(DataTier.Warehouse, segment.Tier);
        Assert.True(plan.IsArchive);
        Assert.Equal(DataStatus.Final, plan.Status);
        Assert.Equal(Accuracy.Exact, plan.Accuracy);
    }

    [Fact]
    public void Archive_ranges_cannot_be_combined_with_live_data()
    {
        var ex = Assert.Throws<InvalidQueryException>(() => Plan("2025-06-01", "2026-12-05"));
        Assert.Equal("ARCHIVE_AND_LIVE", ex.Code);

        // ...but the same range in final mode is fine: it stops at F.
        Assert.True(Plan("2025-06-01", "2026-12-05", mode: QueryMode.Final).IsArchive);
    }

    [Fact]
    public void Half_hour_time_zones_use_minute_rows_for_the_partial_hour_after_midnight()
    {
        // India is UTC+5:30, so local midnight of 5 Dec is 4 Dec 18:30 UTC.
        var now = new DateTimeOffset(2026, 12, 5, 9, 5, 0, TimeSpan.Zero); // 14:35 IST
        var plan = Plan("2026-12-05", "2026-12-05", tenantZone: Kolkata, now: now);

        Assert.Collection(plan.Segments,
            s => Assert.Equal(new PlanSegment(DataTier.Minute, Utc("2026-12-04T18:30:00"), Utc("2026-12-04T19:00:00")), s),
            s => Assert.Equal(new PlanSegment(DataTier.Hour, Utc("2026-12-04T19:00:00"), Utc("2026-12-05T09:00:00")), s),
            s => Assert.Equal(new PlanSegment(DataTier.Minute, Utc("2026-12-05T09:00:00"), Utc("2026-12-05T09:05:00")), s));
    }

    [Fact]
    public void Daylight_saving_day_is_23_hours_long()
    {
        // UK clocks go forward on 29 March 2026: local midnight to midnight is 23 hours.
        var plan = Plan("2026-03-29", "2026-03-29");

        var day = Assert.Single(plan.Segments);
        Assert.Equal(TimeSpan.FromHours(23), day.ToUtc - day.FromUtc);
    }

    [Fact]
    public void Daylight_saving_day_in_autumn_is_25_hours_long()
    {
        // US clocks go back on 1 November 2026.
        var plan = Plan("2026-11-01", "2026-11-01", tenantZone: NewYork);

        var day = Assert.Single(plan.Segments);
        Assert.Equal(TimeSpan.FromHours(25), day.ToUtc - day.FromUtc);
    }

    [Fact]
    public void A_custom_time_zone_is_answered_from_hour_rows()
    {
        var plan = Plan("2026-12-01", "2026-12-05", zone: NewYork);

        Assert.All(plan.Segments, s => Assert.NotEqual(DataTier.Day, s.Tier));
        Assert.Equal(DataStatus.Provisional, plan.Status);
    }

    [Fact]
    public void Hourly_series_is_only_available_for_35_days()
    {
        Assert.Equal(DataStatus.Provisional, Plan("2026-11-20", "2026-12-05", granularity: Granularity.Hour).Status);
        var ex = Assert.Throws<InvalidQueryException>(() => Plan("2026-09-01", "2026-12-05", granularity: Granularity.Hour));
        Assert.Equal("HOURLY_TOO_OLD", ex.Code);
    }

    [Theory]
    [InlineData("2026-12-05", "2026-12-01", "INVALID_RANGE")]   // from after to
    [InlineData("2026-12-06", "2026-12-07", "INVALID_RANGE")]   // entirely in the future
    [InlineData("2024-10-01", "2024-10-31", "RANGE_TOO_OLD")]   // beyond 25 months
    public void Invalid_ranges_are_rejected_with_a_code(string from, string to, string code)
    {
        var ex = Assert.Throws<InvalidQueryException>(() => Plan(from, to));
        Assert.Equal(code, ex.Code);
    }

    [Fact]
    public void A_range_ending_in_the_future_is_cut_at_now()
    {
        var plan = Plan("2026-12-01", "2026-12-31");
        Assert.Equal(Now, plan.WindowEndUtc);
    }
}
