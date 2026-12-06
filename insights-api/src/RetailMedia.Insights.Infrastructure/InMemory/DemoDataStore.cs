using System.Collections.Concurrent;
using RetailMedia.Insights.Application.Abstractions;
using RetailMedia.Insights.Domain.Common;
using RetailMedia.Insights.Domain.Querying;
using RetailMedia.Insights.Domain.Rollups;
using RetailMedia.Insights.Domain.Sketches;
using RetailMedia.Insights.Infrastructure.Persistence;

namespace RetailMedia.Insights.Infrastructure.InMemory;

/// <summary>
/// A self-contained stand-in for Lakebase and the SQL warehouse so the API runs with zero infrastructure.
/// </summary>
/// <remarks>
/// <para>
/// Rows are generated <b>deterministically</b> on demand: the same tenant, campaign, metric and bucket
/// always produce the same customers, so answers are stable across calls and restarts. Customers are
/// drawn from a per-campaign population with a skew (some shoppers are much more active), so unique
/// customers grow sub-linearly with the range - the effect that makes sketches necessary.
/// </para>
/// <para>Demo tenants (see <c>requests.http</c>):</para>
/// <list type="bullet">
/// <item><c>acme</c> - Europe/London - campaigns <c>8812331</c>, <c>8812332</c></item>
/// <item><c>globex</c> - Asia/Kolkata (UTC+5:30, exercises half-hour day boundaries) - campaign <c>7700001</c></item>
/// </list>
/// <para>F (last final day) is "yesterday" once it is past 09:00 in the retailer's time zone, otherwise the
/// day before - mimicking the "final numbers by 09:00" SLA.</para>
/// </remarks>
public sealed class DemoDataStore(IClock clock) : IRollupStore, IArchiveStore, ICampaigns, ITenantSettingsProvider
{
    private sealed record DemoTenant(TimeZoneInfo Zone, string[] Campaigns);

    private static readonly Dictionary<string, DemoTenant> Tenants = new(StringComparer.Ordinal)
    {
        ["acme"] = new(TimeZoneInfo.FindSystemTimeZoneById("Europe/London"), ["8812331", "8812332"]),
        ["globex"] = new(TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"), ["7700001"]),
    };

    // Events per minute at average traffic, and the size of the customer population per metric.
    private static readonly Dictionary<Metric, (double PerMinute, int Population)> Profiles = new()
    {
        [Metric.Impressions] = (5.0, 250_000),
        [Metric.Clicks] = (0.8, 60_000),
        [Metric.ClickToBasket] = (0.2, 15_000),
    };

    private const int MaxMemoisedDayRows = 1_500;
    private readonly ConcurrentDictionary<string, RollupRow> _dayRows = new(StringComparer.Ordinal);

    // ---- ICampaigns -------------------------------------------------------------------------

    public Task<bool> OwnedByAsync(TenantId tenant, CampaignId campaign, CancellationToken cancellationToken) =>
        Task.FromResult(Tenants.TryGetValue(tenant.Value, out var t) && t.Campaigns.Contains(campaign.Value));

    // ---- ITenantSettingsProvider ------------------------------------------------------------

    public Task<TenantSettings> GetAsync(TenantId tenant, CancellationToken cancellationToken)
    {
        if (!Tenants.TryGetValue(tenant.Value, out var t))
        {
            throw new KeyNotFoundException($"Unknown tenant '{tenant}'.");
        }

        var local = TimeZoneInfo.ConvertTime(clock.UtcNow, t.Zone);
        var lastFinal = DateOnly.FromDateTime(local.DateTime).AddDays(local.Hour >= 9 ? -1 : -2);
        return Task.FromResult(new TenantSettings(t.Zone, lastFinal));
    }

    // ---- IRollupStore -----------------------------------------------------------------------

    public Task<IReadOnlyList<RollupRow>> GetRollupsAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        var now = clock.UtcNow;
        IReadOnlyList<RollupRow> rows = segment.Tier switch
        {
            DataTier.Minute => Buckets(segment.FromUtc, segment.ToUtc, TimeSpan.FromMinutes(1))
                .Select(b => LiveRow(DataTier.Minute, tenant, metric, campaign, b, TimeSpan.FromMinutes(1), now)).ToList(),
            DataTier.Hour => Buckets(segment.FromUtc, segment.ToUtc, TimeSpan.FromHours(1))
                .Select(b => LiveRow(DataTier.Hour, tenant, metric, campaign, b, TimeSpan.FromHours(1), now)).ToList(),
            DataTier.Day => Days(segment).Select(d => DayRow(tenant, metric, campaign, d)).ToList(),
            _ => throw new ArgumentOutOfRangeException(nameof(segment), segment.Tier, "Not a roll-up tier."),
        };

        return Task.FromResult(rows);
    }

    // ---- IArchiveStore ----------------------------------------------------------------------

    /// <summary>Exact distinct count over archived days (what the SQL warehouse computes from Delta gold).</summary>
    public Task<ArchiveResult> CountExactAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, Granularity granularity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        var days = Days(segment).Select(d => DayRow(tenant, metric, campaign, d)).ToList();
        var exact = CustomerBitmap.Union(days.Select(d => d.Exact!));
        IReadOnlyList<SeriesPoint>? series = granularity == Granularity.Day
            ? days.Select(d => new SeriesPoint(d.BucketStartUtc, d.Exact!.Count, d.Events)).ToList()
            : null;
        return Task.FromResult(new ArchiveResult(exact.Count, days.Sum(d => d.Events), series));
    }

    // ---- Generation -------------------------------------------------------------------------

    private RollupRow DayRow(TenantId tenant, Metric metric, CampaignId campaign, DateOnly day)
    {
        var key = $"{tenant}|{campaign}|{metric}|{day:yyyyMMdd}";
        if (_dayRows.TryGetValue(key, out var cached))
        {
            return cached;
        }

        var zone = Tenants[tenant.Value].Zone;
        var start = QueryPlanner.StartOfDay(day, zone);
        var end = QueryPlanner.StartOfDay(day.AddDays(1), zone);
        var customers = Draw(tenant, metric, campaign, start, end - start, fraction: 1.0);

        var row = new RollupRow(
            DataTier.Day, start, customers.Count, Sketch(customers), CustomerBitmap.From(customers),
            UpdatedAt: end.AddHours(9)); // written by the nightly reconcile job

        if (_dayRows.Count > MaxMemoisedDayRows)
        {
            _dayRows.Clear(); // crude bound; this is demo code
        }

        _dayRows[key] = row;
        return row;
    }

    private static RollupRow LiveRow(DataTier tier, TenantId tenant, Metric metric, CampaignId campaign, DateTimeOffset bucket, TimeSpan size, DateTimeOffset now)
    {
        // The current bucket is still filling up, and was last written ~2 s ago (streaming freshness).
        var end = bucket + size;
        var fraction = now >= end ? 1.0 : Math.Clamp((now - bucket) / size, 0, 1);
        var customers = Draw(tenant, metric, campaign, bucket, size, fraction);
        var updatedAt = now >= end ? end.AddSeconds(3) : now.AddSeconds(-2);
        return new RollupRow(tier, bucket, customers.Count, Sketch(customers), Exact: null, updatedAt);
    }

    /// <summary>Deterministically draws the customer keys of every event in a bucket (one key per event).</summary>
    private static List<ulong> Draw(TenantId tenant, Metric metric, CampaignId campaign, DateTimeOffset start, TimeSpan size, double fraction)
    {
        var (perMinute, population) = Profiles[metric];
        var seed = (int)(Hash64.Of($"{tenant}|{campaign}|{metric}|{start.UtcTicks}|{size.Ticks}") & 0x7FFFFFFF);
        var random = new Random(seed);

        // Busier in the evening (retailer-agnostic, UTC based), quieter at night.
        var hour = start.UtcDateTime.Hour;
        var diurnal = 0.4 + (1.2 * Math.Pow(Math.Sin(Math.PI * ((hour + 18) % 24) / 24.0), 2));
        var expected = perMinute * size.TotalMinutes * diurnal * fraction;
        var count = (int)Math.Max(0, Math.Round(expected * (0.85 + (0.3 * random.NextDouble()))));

        var campaignSalt = Hash64.Of($"{tenant}|{campaign}");
        var keys = new List<ulong>(count);
        for (var i = 0; i < count; i++)
        {
            // Squaring the uniform draw skews towards low ids: a core of frequent shoppers.
            var u = random.NextDouble();
            var customer = (ulong)(u * u * population);
            keys.Add(campaignSalt ^ customer);
        }

        return keys;
    }

    private static HyperLogLog Sketch(IEnumerable<ulong> customers)
    {
        var hll = new HyperLogLog();
        foreach (var c in customers)
        {
            hll.Add(Hash64.Mix(c));
        }

        return hll;
    }

    private static IEnumerable<DateTimeOffset> Buckets(DateTimeOffset from, DateTimeOffset to, TimeSpan size)
    {
        for (var t = from; t < to; t += size)
        {
            yield return t;
        }
    }

    private static IEnumerable<DateOnly> Days(PlanSegment segment)
    {
        for (var d = segment.FromDay!.Value; d <= segment.ToDay!.Value; d = d.AddDays(1))
        {
            yield return d;
        }
    }
}
