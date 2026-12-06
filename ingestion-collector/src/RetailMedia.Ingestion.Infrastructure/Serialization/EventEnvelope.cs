using System.Text.Json.Serialization;
using RetailMedia.Ingestion.Application.Abstractions;
using RetailMedia.Ingestion.Domain.Events;
using RetailMedia.Ingestion.Domain.Partitioning;
using RetailMedia.Ingestion.Domain.Tenancy;

namespace RetailMedia.Ingestion.Infrastructure.Serialization;

/// <summary>
/// The message value written to <c>events.raw</c> (and to the local spool).
/// </summary>
/// <remarks>
/// A dedicated wire type keeps the Kafka contract independent of the domain model: the domain can be
/// refactored without breaking the Spark jobs that read the topic. Field names are snake_case to
/// match the Delta bronze/silver schema. In production this is a Protobuf message validated against
/// the Glue Schema Registry and compressed with zstd; JSON is used here for readability.
/// </remarks>
public sealed record EventEnvelope(
    [property: JsonPropertyName("schema_version")] int SchemaVersion,
    [property: JsonPropertyName("tenant_id")] string TenantId,
    [property: JsonPropertyName("event_id")] Guid EventId,
    [property: JsonPropertyName("event_type")] string EventType,
    [property: JsonPropertyName("occurred_at")] DateTimeOffset OccurredAt,
    [property: JsonPropertyName("received_at")] DateTimeOffset ReceivedAt,
    [property: JsonPropertyName("partition_key")] string PartitionKey,
    [property: JsonPropertyName("attributable")] bool Attributable,
    [property: JsonPropertyName("user_hash")] string? UserHash,
    [property: JsonPropertyName("device_hash")] string? DeviceHash,
    [property: JsonPropertyName("session_id")] string? SessionId,
    [property: JsonPropertyName("campaign_id")] string? CampaignId,
    [property: JsonPropertyName("click_id")] string? ClickId,
    [property: JsonPropertyName("sku")] string? Sku,
    [property: JsonPropertyName("quantity")] int? Quantity,
    [property: JsonPropertyName("unit_price")] long? UnitPrice,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("order_id")] string? OrderId,
    [property: JsonPropertyName("page_url")] string? PageUrl,
    [property: JsonPropertyName("ip_truncated")] string? TruncatedIp,
    [property: JsonPropertyName("user_agent")] string? UserAgent,
    [property: JsonPropertyName("signed")] bool Signed)
{
    /// <summary>Maps the domain event to its wire form.</summary>
    public static EventEnvelope From(CollectedEvent e) => new(
        CollectedEvent.SchemaVersion, e.TenantId.Value, e.EventId, e.Type.ToWireName(), e.OccurredAt, e.ReceivedAt,
        e.PartitionKey.Value, e.PartitionKey.Attributable, e.HashedUserId, e.HashedDeviceId, e.SessionId, e.CampaignId,
        e.ClickId, e.Sku, e.Quantity, e.UnitPrice, e.Currency, e.OrderId, e.PageUrl, e.TruncatedIp, e.UserAgent, e.Signed);

    /// <summary>Maps back to the domain event (used when replaying the spool).</summary>
    public CollectedEvent ToDomain()
    {
        if (!EventTypeNames.TryParse(EventType, out var type))
        {
            throw new InvalidDataException($"Unknown event type '{EventType}' in spooled envelope.");
        }

        return new CollectedEvent(
            new TenantId(TenantId), EventId, type, OccurredAt, ReceivedAt, new PartitionKey(PartitionKey, Attributable),
            UserHash, DeviceHash, SessionId, CampaignId, ClickId, Sku, Quantity, UnitPrice, Currency, OrderId, PageUrl,
            TruncatedIp, UserAgent, Signed);
    }
}

/// <summary>Message value written to <c>events.dlq</c>: metadata only, never the raw payload.</summary>
public sealed record RejectedEnvelope(
    [property: JsonPropertyName("tenant_id")] string TenantId,
    [property: JsonPropertyName("index")] int Index,
    [property: JsonPropertyName("event_id")] string? EventId,
    [property: JsonPropertyName("reason")] string Reason,
    [property: JsonPropertyName("detail")] string? Detail,
    [property: JsonPropertyName("received_at")] DateTimeOffset ReceivedAt)
{
    public static RejectedEnvelope From(RejectedEvent r) =>
        new(r.TenantId.Value, r.Index, r.EventId, r.Reason.ToString(), r.Detail, r.ReceivedAt);
}

/// <summary>
/// System.Text.Json source generation: no reflection on the hot path, lower latency and
/// allocation, and trimming/AOT friendly.
/// </summary>
[JsonSourceGenerationOptions(DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(EventEnvelope))]
[JsonSerializable(typeof(List<EventEnvelope>))]
[JsonSerializable(typeof(RejectedEnvelope))]
public sealed partial class EnvelopeJsonContext : JsonSerializerContext;
