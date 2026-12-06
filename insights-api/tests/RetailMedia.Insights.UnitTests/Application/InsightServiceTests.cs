using System.Collections.Concurrent;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetailMedia.Insights.Application.Abstractions;
using RetailMedia.Insights.Application.Common;
using RetailMedia.Insights.Application.Insights;
using RetailMedia.Insights.Domain.Common;
using RetailMedia.Insights.Domain.Querying;
using RetailMedia.Insights.Domain.Rollups;
using RetailMedia.Insights.Domain.Sketches;
using RetailMedia.Insights.Infrastructure.Caching;

namespace RetailMedia.Insights.UnitTests.Application;

public class InsightServiceTests
{
    private static readonly TenantId Acme = new("acme");
    private static readonly TenantId Globex = new("globex");
    private static readonly CampaignId Campaign = new("8812331");
    private static readonly DateTimeOffset Now = new(2026, 12, 5, 14, 30, 0, TimeSpan.Zero);

    private readonly FakeClock _clock = new(Now);
    private readonly FakeRepository _repository = new();
    private readonly MemoryInsightCache _cache = new(new MemoryCache(new MemoryCacheOptions()));

    private InsightService CreateService() => new(
        new FakeCampaigns(),
        new FakeSettings(),
        _cache,
        new QueryPlanner(new RetentionPolicy()),
        _repository,
        _clock,
        new SingleFlight<InsightResponse>(),
        new InsightsTelemetry(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>()),
        Options.Create(new InsightsOptions()),
        NullLogger<InsightService>.Instance);

    private static InsightQuery Query(string from = "2026-11-01", string to = "2026-12-05") =>
        new() { From = DateOnly.Parse(from), To = DateOnly.Parse(to) };

    [Fact]
    public async Task Returns_a_labelled_answer()
    {
        var result = await CreateService().UniqueCustomersAsync(Acme, Metric.Clicks, Campaign, Query(), default);

        Assert.NotNull(result);
        Assert.Equal(DataStatus.Mixed, result.Status);
        Assert.Equal("hll, within 1%", result.Accuracy);
        Assert.Equal(3, result.UniqueCustomers); // customers 1..3 appear in every row; merged, not summed
        Assert.NotNull(result.FreshnessSeconds);
    }

    [Fact]
    public async Task Another_tenants_campaign_looks_missing()
    {
        var result = await CreateService().UniqueCustomersAsync(Globex, Metric.Clicks, Campaign, Query(), default);

        Assert.Null(result);               // -> 404, not 403
        Assert.Equal(0, _repository.Calls); // and no data was read
    }

    [Fact]
    public async Task Second_identical_request_is_served_from_cache()
    {
        var service = CreateService();
        await service.UniqueCustomersAsync(Acme, Metric.Clicks, Campaign, Query(), default);
        var callsAfterFirst = _repository.Calls;

        await service.UniqueCustomersAsync(Acme, Metric.Clicks, Campaign, Query(), default);

        Assert.Equal(callsAfterFirst, _repository.Calls);
    }

    [Fact]
    public async Task When_stores_fail_a_recent_answer_is_served_as_stale()
    {
        var service = CreateService();
        await service.UniqueCustomersAsync(Acme, Metric.Clicks, Campaign, Query(), default);

        _clock.UtcNow = Now.AddSeconds(30); // the 5 s fresh TTL has passed
        _repository.Fail = true;
        var result = await service.UniqueCustomersAsync(Acme, Metric.Clicks, Campaign, Query(), default);

        Assert.Equal(DataStatus.Stale, result!.Status);
    }

    [Fact]
    public async Task When_stores_fail_and_nothing_is_cached_the_error_surfaces()
    {
        _repository.Fail = true;
        await Assert.ThrowsAsync<DataSourceUnavailableException>(() =>
            CreateService().UniqueCustomersAsync(Acme, Metric.Clicks, Campaign, Query(), default));
    }

    [Fact]
    public async Task Identical_concurrent_requests_share_one_query()
    {
        _repository.Delay = TimeSpan.FromMilliseconds(100);
        var service = CreateService();

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            service.UniqueCustomersAsync(Acme, Metric.Clicks, Campaign, Query(), default)));

        Assert.Equal(3, _repository.Calls); // one read per plan segment (day, hour, minute), not 20 x 3
    }

    [Fact]
    public async Task Unknown_time_zone_is_a_bad_request()
    {
        var query = new InsightQuery { From = new DateOnly(2026, 12, 1), To = new DateOnly(2026, 12, 5), Tz = "Mars/Olympus" };
        var ex = await Assert.ThrowsAsync<InvalidQueryException>(() =>
            CreateService().UniqueCustomersAsync(Acme, Metric.Clicks, Campaign, query, default));
        Assert.Equal("INVALID_TIMEZONE", ex.Code);
    }

    private sealed class FakeClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow { get; set; } = now;
    }

    private sealed class FakeCampaigns : ICampaigns
    {
        public Task<bool> OwnedByAsync(TenantId tenant, CampaignId campaign, CancellationToken cancellationToken) =>
            Task.FromResult(tenant == Acme && campaign == Campaign);
    }

    private sealed class FakeSettings : ITenantSettingsProvider
    {
        public Task<TenantSettings> GetAsync(TenantId tenant, CancellationToken cancellationToken) =>
            Task.FromResult(new TenantSettings(TimeZoneInfo.FindSystemTimeZoneById("Europe/London"), new DateOnly(2026, 12, 4)));
    }

    private sealed class FakeRepository : IInsightRepository
    {
        private int _calls;
        public int Calls => _calls;
        public bool Fail { get; set; }
        public TimeSpan Delay { get; set; }

        public async Task<IReadOnlyList<RollupRow>> GetRollupsAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref _calls);
            await Task.Delay(Delay, cancellationToken);
            if (Fail)
            {
                throw new DataSourceUnavailableException("down");
            }

            var hll = new HyperLogLog();
            foreach (var c in new ulong[] { 1, 2, 3 })
            {
                hll.Add(Hash64.Mix(c));
            }

            return [new RollupRow(segment.Tier, segment.FromUtc, 3, hll, CustomerBitmap.From([1, 2, 3]), Now.AddSeconds(-2))];
        }

        public Task<ArchiveResult> CountExactAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, Granularity granularity, CancellationToken cancellationToken) =>
            Task.FromResult(new ArchiveResult(10, 20, null));
    }
}

public class SingleFlightTests
{
    [Fact]
    public async Task Entry_is_removed_after_the_work_completes_even_if_the_caller_gave_up()
    {
        var flight = new SingleFlight<int>();
        var gate = new TaskCompletionSource<int>();
        using var cts = new CancellationTokenSource();

        var waiting = flight.RunAsync("k", () => gate.Task, cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(1, flight.InFlight);

        gate.SetResult(42);
        await Task.Yield();
        Assert.Equal(0, flight.InFlight);
        Assert.Equal(7, await flight.RunAsync("k", () => Task.FromResult(7), default)); // fresh run, not the old result
    }
}
