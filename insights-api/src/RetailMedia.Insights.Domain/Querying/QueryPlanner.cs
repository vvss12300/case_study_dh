using RetailMedia.Insights.Domain.Rollups;

namespace RetailMedia.Insights.Domain.Querying;

/// <summary>Turns a date range into the set of pre-aggregated tiers that answer it.</summary>
public interface IQueryPlanner
{
    /// <summary>Builds the plan.</summary>
    /// <exception cref="InvalidQueryException">The request cannot be answered as asked.</exception>
    QueryPlan Plan(PlanRequest request);
}

/// <summary>
/// The query planner from the "Data Retrieval" page of the design. Pure: no I/O, no clock, no state.
/// </summary>
/// <remarks>
/// <para>F is the last reconciled day. The rule table it implements:</para>
/// <list type="table">
/// <listheader><term>Requested range</term><description>Read from / status / cache TTL</description></listheader>
/// <item><term>Today only (after F)</term><description>minute + hour rows, merge HLL / provisional / 5 s</description></item>
/// <item><term>Fully before F, within 13 months</term><description>day rows, merge exact bitmaps / final / 24 h</description></item>
/// <item><term>Crosses F</term><description>day + hour + minute rows, merge HLL / mixed / 5 s</description></item>
/// <item><term>Older than 13 months</term><description>Delta gold via SQL warehouse, exact / final / 24 h</description></item>
/// </list>
/// <para>The live part after F is split so each slice uses the cheapest tier: whole UTC hours from hour
/// rows, and the partial hours at the edges from minute rows. That also handles retailers in time zones
/// with half-hour offsets (e.g. India, UTC+5:30), whose midnight falls at :30 UTC.</para>
/// <para>Daylight saving is handled by converting retailer-local midnights with <see cref="TimeZoneInfo"/>:
/// a day can be 23 or 25 hours long, and the plan follows that exactly.</para>
/// </remarks>
public sealed class QueryPlanner(RetentionPolicy retention) : IQueryPlanner
{
    /// <inheritdoc />
    public QueryPlan Plan(PlanRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var r = request;

        var today = LocalDate(r.Now, r.TimeZone);
        var to = r.To > today ? today : r.To; // ranges ending in the future are cut at today

        if (r.From > r.To)
        {
            throw new InvalidQueryException("INVALID_RANGE", "'from' must be on or before 'to'.");
        }

        if (r.From > today)
        {
            throw new InvalidQueryException("INVALID_RANGE", "'from' is in the future.");
        }

        if (r.From < today.AddMonths(-retention.MaxRangeMonths))
        {
            throw new InvalidQueryException("RANGE_TOO_OLD", $"Data is kept for {retention.MaxRangeMonths} months.");
        }

        var start = StartOfDay(r.From, r.TimeZone);
        var end = Min(StartOfDay(to.AddDays(1), r.TimeZone), r.Now);
        var finalEnd = StartOfDay(r.LastFinalDay.AddDays(1), r.TenantTimeZone); // everything before is reconciled

        switch (r.Mode)
        {
            case QueryMode.Final:
                end = Min(end, finalEnd);
                if (start >= end)
                {
                    throw new InvalidQueryException("NO_FINAL_DATA", $"No reconciled data in range yet; the last final day is {r.LastFinalDay:yyyy-MM-dd}.");
                }

                break;

            case QueryMode.Live:
                start = Max(start, finalEnd);
                if (start >= end)
                {
                    throw new InvalidQueryException("NO_LIVE_DATA", $"The whole range is reconciled (last final day {r.LastFinalDay:yyyy-MM-dd}); use mode=final or auto.");
                }

                break;
        }

        var sameZone = r.TimeZone.Id == r.TenantTimeZone.Id || r.TimeZone.HasSameRules(r.TenantTimeZone);

        // 1. Older than the 13 months kept in Lakebase: answer from Delta gold through the SQL warehouse.
        var archiveBoundary = StartOfDay(LocalDate(r.Now, r.TenantTimeZone).AddMonths(-retention.DayRowMonths), r.TenantTimeZone);
        if (start < archiveBoundary)
        {
            return PlanArchive(r, start, end, finalEnd, sameZone);
        }

        // 2. Hourly series, or a time zone other than the retailer's: day rows cannot be used (they are cut
        //    at the retailer's midnight), so answer from hour rows within their 35-day retention.
        if (r.Granularity == Granularity.Hour || !sameZone)
        {
            return PlanFromHourRows(r, start, end);
        }

        // 3. Normal case: final days from day rows, the rest from hour + minute rows.
        var segments = new List<PlanSegment>();
        if (start < finalEnd)
        {
            var dayEnd = Min(end, finalEnd);
            segments.Add(new PlanSegment(DataTier.Day, start, dayEnd, LocalDate(start, r.TenantTimeZone), LocalDate(dayEnd.AddTicks(-1), r.TenantTimeZone)));
        }

        if (end > finalEnd)
        {
            segments.AddRange(LiveSegments(Max(start, finalEnd), end, r.Now));
        }

        CheckSeriesPoints(r.Granularity, start, end);

        var hasFinal = segments.Exists(s => s.Tier == DataTier.Day);
        var hasLive = segments.Exists(s => s.Tier is DataTier.Hour or DataTier.Minute);
        var status = (hasFinal, hasLive) switch
        {
            (true, false) => DataStatus.Final,
            (false, true) => DataStatus.Provisional,
            _ => DataStatus.Mixed,
        };

        return new QueryPlan(
            segments,
            status,
            status == DataStatus.Final ? Accuracy.Exact : Accuracy.Approximate, // day rows keep an HLL too, so mixed can merge
            status == DataStatus.Final ? retention.FinalCacheTtl : retention.LiveCacheTtl,
            r.Granularity,
            r.TimeZone,
            start,
            end);
    }

    private QueryPlan PlanArchive(PlanRequest r, DateTimeOffset start, DateTimeOffset end, DateTimeOffset finalEnd, bool sameZone)
    {
        if (end > finalEnd)
        {
            // Exact distinct counts from the warehouse cannot be merged with HLL sketches from today.
            throw new InvalidQueryException("ARCHIVE_AND_LIVE",
                $"Ranges older than {retention.DayRowMonths} months are final-only. End the range on or before the last final day, or use mode=final.");
        }

        if (r.Granularity == Granularity.Hour)
        {
            throw new InvalidQueryException("HOURLY_TOO_OLD", $"Hourly data is kept for {retention.HourRows.TotalDays:0} days.");
        }

        if (!sameZone)
        {
            throw new InvalidQueryException("TIMEZONE_NOT_SUPPORTED", "Archived data is aggregated in the retailer's time zone; omit 'tz'.");
        }

        CheckSeriesPoints(r.Granularity, start, end);
        var segment = new PlanSegment(DataTier.Warehouse, start, end, LocalDate(start, r.TenantTimeZone), LocalDate(end.AddTicks(-1), r.TenantTimeZone));
        return new QueryPlan([segment], DataStatus.Final, Accuracy.Exact, retention.FinalCacheTtl, r.Granularity, r.TimeZone, start, end);
    }

    private QueryPlan PlanFromHourRows(PlanRequest r, DateTimeOffset start, DateTimeOffset end)
    {
        if (start < r.Now - retention.HourRows)
        {
            throw r.Granularity == Granularity.Hour
                ? new InvalidQueryException("HOURLY_TOO_OLD", $"Hourly data is kept for {retention.HourRows.TotalDays:0} days.")
                : new InvalidQueryException("TIMEZONE_NOT_SUPPORTED", $"A custom 'tz' is supported for the last {retention.HourRows.TotalDays:0} days only.");
        }

        CheckSeriesPoints(r.Granularity, start, end);
        return new QueryPlan(
            LiveSegments(start, end, r.Now).ToList(),
            DataStatus.Provisional, // hour rows are streaming roll-ups, not reconciled
            Accuracy.Approximate,
            retention.LiveCacheTtl,
            r.Granularity,
            r.TimeZone,
            start,
            end);
    }

    /// <summary>
    /// Splits <c>[a, b)</c> into minute rows for partial hours at the edges and hour rows for whole hours.
    /// If an edge is older than the minute-row retention it is widened to the whole hour instead.
    /// </summary>
    private IEnumerable<PlanSegment> LiveSegments(DateTimeOffset a, DateTimeOffset b, DateTimeOffset now)
    {
        var firstWholeHour = CeilHour(a);
        var lastWholeHour = FloorHour(b);
        var minuteCutoff = now - retention.MinuteRows;

        if (firstWholeHour >= lastWholeHour)
        {
            yield return Edge(a, b);
            yield break;
        }

        if (a < firstWholeHour)
        {
            yield return Edge(a, firstWholeHour);
        }

        yield return new PlanSegment(DataTier.Hour, firstWholeHour, lastWholeHour);

        if (lastWholeHour < b)
        {
            yield return Edge(lastWholeHour, b);
        }

        PlanSegment Edge(DateTimeOffset from, DateTimeOffset to) => from >= minuteCutoff
            ? new PlanSegment(DataTier.Minute, from, to)
            : new PlanSegment(DataTier.Hour, FloorHour(from), CeilHour(to));
    }

    private void CheckSeriesPoints(Granularity granularity, DateTimeOffset start, DateTimeOffset end)
    {
        var points = granularity switch
        {
            Granularity.Hour => Math.Ceiling((end - start).TotalHours),
            Granularity.Day => Math.Ceiling((end - start).TotalDays) + 1,
            _ => 1,
        };

        if (points > retention.MaxSeriesPoints)
        {
            throw new InvalidQueryException("TOO_MANY_POINTS", $"At most {retention.MaxSeriesPoints} points per series; use a coarser granularity or a shorter range.");
        }
    }

    /// <summary>The calendar date of <paramref name="instant"/> in <paramref name="zone"/>.</summary>
    public static DateOnly LocalDate(DateTimeOffset instant, TimeZoneInfo zone) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(instant, zone).DateTime);

    /// <summary>The instant local midnight of <paramref name="day"/> begins in <paramref name="zone"/> (DST aware).</summary>
    public static DateTimeOffset StartOfDay(DateOnly day, TimeZoneInfo zone)
    {
        var local = day.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);

        // In the rare zones where DST starts at midnight, 00:00 does not exist; the day starts at the first valid minute.
        while (zone.IsInvalidTime(local))
        {
            local = local.AddMinutes(30);
        }

        return new DateTimeOffset(local, zone.GetUtcOffset(local)).ToUniversalTime();
    }

    private static DateTimeOffset FloorHour(DateTimeOffset t) => new(t.UtcDateTime.Ticks / TimeSpan.TicksPerHour * TimeSpan.TicksPerHour, TimeSpan.Zero);

    private static DateTimeOffset CeilHour(DateTimeOffset t)
    {
        var floor = FloorHour(t);
        return floor == t ? floor : floor.AddHours(1);
    }

    private static DateTimeOffset Min(DateTimeOffset a, DateTimeOffset b) => a < b ? a : b;

    private static DateTimeOffset Max(DateTimeOffset a, DateTimeOffset b) => a > b ? a : b;
}
