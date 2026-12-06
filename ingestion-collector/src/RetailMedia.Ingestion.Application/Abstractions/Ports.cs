using RetailMedia.Ingestion.Domain.Events;
using RetailMedia.Ingestion.Domain.Tenancy;

namespace RetailMedia.Ingestion.Application.Abstractions;

// -----------------------------------------------------------------------------
// Ports (Clean Architecture "interfaces owned by the use cases").
// The Application layer says WHAT it needs; Infrastructure decides HOW
// (Kafka on MSK, local disk, Secrets Manager...). Swapping Kafka for Kinesis
// would mean one new adapter and no change in this project.
// -----------------------------------------------------------------------------

/// <summary>Abstracts the system clock so time-based rules are unit testable.</summary>
public interface IClock
{
    /// <summary>Current UTC time.</summary>
    DateTimeOffset UtcNow { get; }
}

/// <summary>Looks up retailers by their credentials.</summary>
public interface ITenantDirectory
{
    /// <summary>Finds the tenant that owns <paramref name="writeKey"/>, or <c>null</c> if the key is unknown.</summary>
    ValueTask<TenantProfile?> FindByWriteKeyAsync(string writeKey, CancellationToken cancellationToken);
}

/// <summary>Writes accepted events to the durable event log (Kafka topic <c>events.raw</c>).</summary>
public interface IEventPublisher
{
    /// <summary>
    /// Publishes all events and returns only when <b>every</b> event is acknowledged by the broker
    /// (<c>acks=all</c>, idempotent producer).
    /// </summary>
    /// <exception cref="EventPublishException">At least one event was not acknowledged in time.</exception>
    Task PublishAsync(IReadOnlyList<CollectedEvent> events, CancellationToken cancellationToken);

    /// <summary>
    /// Best-effort write of rejection metadata to the dead-letter topic (<c>events.dlq</c>) for
    /// data-quality dashboards. Never contains the raw payload, so no personal data reaches the DLQ.
    /// </summary>
    Task PublishRejectedAsync(IReadOnlyList<RejectedEvent> rejected, CancellationToken cancellationToken);
}

/// <summary>
/// Local, durable fallback used when the broker is slow or unavailable. A background
/// service replays spooled events to Kafka once it recovers.
/// </summary>
public interface IEventSpool
{
    /// <summary>Durably stores the events on local disk (fsync before returning).</summary>
    Task SpoolAsync(IReadOnlyList<CollectedEvent> events, CancellationToken cancellationToken);

    /// <summary>Number of spooled batches still waiting to be replayed. Exposed as a metric and alert.</summary>
    int PendingBatches { get; }
}

/// <summary>Raised by <see cref="IEventPublisher"/> when the broker did not acknowledge every event.</summary>
public sealed class EventPublishException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>Metadata about one rejected event, for the DLQ and the API response.</summary>
/// <param name="TenantId">Retailer.</param>
/// <param name="Index">Position of the event in the submitted batch.</param>
/// <param name="EventId">The event id if it could be read.</param>
/// <param name="Reason">Why it was rejected.</param>
/// <param name="Detail">Short human readable detail, e.g. the missing field name.</param>
/// <param name="ReceivedAt">When the collector received the batch.</param>
public sealed record RejectedEvent(TenantId TenantId, int Index, string? EventId, RejectionReason Reason, string? Detail, DateTimeOffset ReceivedAt);
