using System.Diagnostics;
using Microsoft.Extensions.Logging;
using RetailMedia.Ingestion.Application.Abstractions;
using RetailMedia.Ingestion.Application.Contracts;
using RetailMedia.Ingestion.Application.Diagnostics;
using RetailMedia.Ingestion.Application.Validation;
using RetailMedia.Ingestion.Domain.Events;
using RetailMedia.Ingestion.Domain.Partitioning;
using RetailMedia.Ingestion.Domain.Privacy;
using RetailMedia.Ingestion.Domain.Tenancy;

namespace RetailMedia.Ingestion.Application.Ingestion;

/// <summary>Input to the ingest use case. Built by the API after authentication.</summary>
/// <param name="Tenant">The authenticated tenant.</param>
/// <param name="Signed">True when the request was HMAC-signed.</param>
/// <param name="Events">Events from the request body.</param>
/// <param name="ClientIp">Caller IP (from the ALB's X-Forwarded-For). Truncated before publishing.</param>
/// <param name="UserAgent">Caller user agent.</param>
public sealed record IngestEventBatchCommand(TenantProfile Tenant, bool Signed, IReadOnlyList<IncomingEvent> Events, string? ClientIp, string? UserAgent);

/// <summary>Overall outcome of a batch.</summary>
public enum IngestStatus
{
    /// <summary>Every valid event is acknowledged by Kafka. HTTP 200.</summary>
    Accepted,

    /// <summary>Kafka did not acknowledge in time; events were spooled. HTTP 503 + Retry-After so the SDK retries.</summary>
    Unavailable,
}

/// <summary>Result of the ingest use case.</summary>
/// <param name="Status">Overall status.</param>
/// <param name="AcceptedCount">Events acknowledged (0 when <see cref="IngestStatus.Unavailable"/>).</param>
/// <param name="Rejected">Events rejected by validation; the caller must not retry these.</param>
public sealed record IngestEventBatchResult(IngestStatus Status, int AcceptedCount, IReadOnlyList<RejectedEvent> Rejected);

/// <summary>
/// The core use case of the collector: validate, pseudonymise, publish, and only then acknowledge.
/// </summary>
/// <remarks>
/// <para><b>Durability contract: "no loss once acknowledged".</b> The handler returns
/// <see cref="IngestStatus.Accepted"/> only after Kafka confirmed every valid event
/// (idempotent producer, <c>acks=all</c>). If Kafka is slow or down:</para>
/// <list type="number">
/// <item>the events are spooled to local disk (best effort extra safety),</item>
/// <item>the caller receives 503 + <c>Retry-After</c>, so the SDK keeps its copy and retries,</item>
/// <item>the spool is replayed when Kafka recovers. Duplicates from replay + retry are removed
/// downstream by <c>eventId</c>, so counts are not inflated.</item>
/// </list>
/// </remarks>
public sealed partial class IngestEventBatchHandler(
    EventValidator validator,
    IEventPublisher publisher,
    IEventSpool spool,
    IClock clock,
    IngestionTelemetry telemetry,
    ILogger<IngestEventBatchHandler> logger)
{
    /// <summary>Runs the use case.</summary>
    public async Task<IngestEventBatchResult> HandleAsync(IngestEventBatchCommand command, CancellationToken cancellationToken)
    {
        using var activity = telemetry.ActivitySource.StartActivity("ingest.batch");
        var tenant = command.Tenant;
        activity?.SetTag("tenant_id", tenant.TenantId.Value);
        activity?.SetTag("batch.size", command.Events.Count);

        var receivedAt = clock.UtcNow;
        var accepted = new List<CollectedEvent>(command.Events.Count);
        var rejected = new List<RejectedEvent>();
        var seen = new HashSet<Guid>();
        var truncatedIp = IpTruncator.Truncate(command.ClientIp);

        for (var i = 0; i < command.Events.Count; i++)
        {
            var incoming = command.Events[i];
            var result = validator.Validate(incoming, command.Signed);

            if (result.IsValid && !seen.Add(result.EventId))
            {
                result = EventValidationResult.Reject(RejectionReason.DuplicateInBatch);
            }

            if (!result.IsValid)
            {
                rejected.Add(new RejectedEvent(tenant.TenantId, i, incoming.EventId, result.Reason!.Value, result.Detail, receivedAt));
                telemetry.Rejected(tenant.TenantId.Value, result.Reason!.Value);
                continue;
            }

            accepted.Add(ToCollectedEvent(tenant, command, incoming, result, receivedAt, truncatedIp));
        }

        if (rejected.Count > 0)
        {
            await PublishRejectionsBestEffortAsync(rejected, cancellationToken);
        }

        if (accepted.Count == 0)
        {
            return new IngestEventBatchResult(IngestStatus.Accepted, 0, rejected);
        }

        var stopwatch = Stopwatch.StartNew();
        try
        {
            await publisher.PublishAsync(accepted, cancellationToken);
            telemetry.PublishDuration(stopwatch.Elapsed.TotalMilliseconds, success: true);
            telemetry.Accepted(tenant.TenantId.Value, accepted.Count);
            return new IngestEventBatchResult(IngestStatus.Accepted, accepted.Count, rejected);
        }
        catch (EventPublishException ex)
        {
            telemetry.PublishDuration(stopwatch.Elapsed.TotalMilliseconds, success: false);
            activity?.SetStatus(ActivityStatusCode.Error, "kafka unavailable");
            LogKafkaUnavailable(ex, accepted.Count, tenant.TenantId.Value);
            await SpoolBestEffortAsync(tenant, accepted, cancellationToken);
            return new IngestEventBatchResult(IngestStatus.Unavailable, 0, rejected);
        }
    }

    private static CollectedEvent ToCollectedEvent(
        TenantProfile tenant, IngestEventBatchCommand command, IncomingEvent e, EventValidationResult v, DateTimeOffset receivedAt, string? truncatedIp)
    {
        // Privacy (control E): raw ids never leave this method.
        var hashedUser = IdentityHasher.Hash(tenant.HashSalt, e.UserId);
        var hashedDevice = IdentityHasher.Hash(tenant.HashSalt, e.DeviceId);

        return new CollectedEvent(
            TenantId: tenant.TenantId,
            EventId: v.EventId,
            Type: v.Type,
            OccurredAt: v.OccurredAt,
            ReceivedAt: receivedAt,
            PartitionKey: PartitionKey.For(tenant.TenantId, hashedUser, hashedDevice),
            HashedUserId: hashedUser,
            HashedDeviceId: hashedDevice,
            SessionId: e.SessionId,
            CampaignId: e.CampaignId,
            ClickId: e.ClickId,
            Sku: e.Sku,
            Quantity: e.Quantity,
            UnitPrice: e.UnitPrice,
            Currency: e.Currency,
            OrderId: e.OrderId,
            PageUrl: PageUrlSanitizer.Sanitize(e.PageUrl),
            TruncatedIp: truncatedIp,
            UserAgent: command.UserAgent,
            Signed: command.Signed);
    }

    private async Task PublishRejectionsBestEffortAsync(IReadOnlyList<RejectedEvent> rejected, CancellationToken cancellationToken)
    {
        try
        {
            await publisher.PublishRejectedAsync(rejected, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The DLQ is diagnostic only; losing it must never fail the request.
            LogDlqFailed(ex, rejected.Count);
        }
    }

    private async Task SpoolBestEffortAsync(TenantProfile tenant, IReadOnlyList<CollectedEvent> events, CancellationToken cancellationToken)
    {
        try
        {
            await spool.SpoolAsync(events, cancellationToken);
            telemetry.Spooled(tenant.TenantId.Value, events.Count);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // We are about to return 503, so the SDK still holds the events: nothing is lost.
            LogSpoolFailed(ex, events.Count, tenant.TenantId.Value);
        }
    }

    // Source-generated logging: no boxing or parsing of the template at runtime (this is the hot path).
    [LoggerMessage(EventId = 1001, Level = LogLevel.Warning, Message = "Kafka did not acknowledge {Count} events for {TenantId}; spooling")]
    private partial void LogKafkaUnavailable(Exception ex, int count, string tenantId);

    [LoggerMessage(EventId = 1002, Level = LogLevel.Warning, Message = "Could not write {Count} rejections to the DLQ")]
    private partial void LogDlqFailed(Exception ex, int count);

    [LoggerMessage(EventId = 1003, Level = LogLevel.Error, Message = "Spooling failed for {Count} events of {TenantId}; relying on SDK retry")]
    private partial void LogSpoolFailed(Exception ex, int count, string tenantId);
}
