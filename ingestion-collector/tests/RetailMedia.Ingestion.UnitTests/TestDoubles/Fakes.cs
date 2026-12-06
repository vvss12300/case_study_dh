using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using RetailMedia.Ingestion.Application;
using RetailMedia.Ingestion.Application.Abstractions;
using RetailMedia.Ingestion.Application.Contracts;
using RetailMedia.Ingestion.Application.Diagnostics;
using RetailMedia.Ingestion.Application.Ingestion;
using RetailMedia.Ingestion.Application.Validation;
using RetailMedia.Ingestion.Domain.Events;
using RetailMedia.Ingestion.Domain.Tenancy;

namespace RetailMedia.Ingestion.UnitTests.TestDoubles;

/// <summary>Hand-written test doubles: simpler to read than a mocking library and fully deterministic.</summary>
internal sealed class FakeClock(DateTimeOffset now) : IClock
{
    public DateTimeOffset UtcNow { get; set; } = now;
}

internal sealed class FakePublisher : IEventPublisher
{
    public List<CollectedEvent> Published { get; } = [];
    public List<RejectedEvent> Rejected { get; } = [];
    public bool Fail { get; set; }

    public Task PublishAsync(IReadOnlyList<CollectedEvent> events, CancellationToken cancellationToken)
    {
        if (Fail)
        {
            throw new EventPublishException("broker down");
        }

        Published.AddRange(events);
        return Task.CompletedTask;
    }

    public Task PublishRejectedAsync(IReadOnlyList<RejectedEvent> rejected, CancellationToken cancellationToken)
    {
        Rejected.AddRange(rejected);
        return Task.CompletedTask;
    }
}

internal sealed class FakeSpool : IEventSpool
{
    public List<CollectedEvent> Spooled { get; } = [];
    public int PendingBatches { get; private set; }

    public Task SpoolAsync(IReadOnlyList<CollectedEvent> events, CancellationToken cancellationToken)
    {
        Spooled.AddRange(events);
        PendingBatches++;
        return Task.CompletedTask;
    }
}

internal sealed class FakeTenantDirectory(params (string Key, TenantProfile Tenant)[] tenants) : ITenantDirectory
{
    public ValueTask<TenantProfile?> FindByWriteKeyAsync(string writeKey, CancellationToken cancellationToken) =>
        ValueTask.FromResult<TenantProfile?>(tenants.FirstOrDefault(t => t.Key == writeKey).Tenant);
}

internal static class TestData
{
    public static readonly DateTimeOffset Now = new(2026, 12, 5, 14, 30, 0, TimeSpan.Zero);

    public static TenantProfile Acme(bool active = true) => new(
        new TenantId("acme"), "Acme", new HashSet<string> { "https://shop.acme.example" },
        Encoding.UTF8.GetBytes("salt-acme"), Encoding.UTF8.GetBytes("secret-acme"), active);

    public static TenantProfile Globex() => new(
        new TenantId("globex"), "Globex", new HashSet<string>(),
        Encoding.UTF8.GetBytes("salt-globex"), Encoding.UTF8.GetBytes("secret-globex"), true);

    public static IOptions<IngestionOptions> Options(Action<IngestionOptions>? configure = null)
    {
        var o = new IngestionOptions();
        configure?.Invoke(o);
        return Microsoft.Extensions.Options.Options.Create(o);
    }

    public static IncomingEvent Click(string? id = null, string? userId = "user-42") => new()
    {
        EventId = id ?? Guid.NewGuid().ToString(),
        Type = "ad_click",
        OccurredAt = Now.AddSeconds(-3),
        UserId = userId,
        CampaignId = "8812331",
        ClickId = "clk-1",
        Consent = true,
        PageUrl = "https://shop.acme.example/p/123?email=a@b.com",
    };

    public static IngestionTelemetry Telemetry() =>
        new(new ServiceCollection().AddMetrics().BuildServiceProvider().GetRequiredService<System.Diagnostics.Metrics.IMeterFactory>());

    public static IngestEventBatchHandler Handler(FakePublisher publisher, FakeSpool spool, FakeClock? clock = null)
    {
        clock ??= new FakeClock(Now);
        return new IngestEventBatchHandler(
            new EventValidator(clock, Options()), publisher, spool, clock, Telemetry(), NullLogger<IngestEventBatchHandler>.Instance);
    }
}
