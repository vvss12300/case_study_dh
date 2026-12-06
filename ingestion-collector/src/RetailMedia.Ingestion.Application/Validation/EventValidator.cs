using Microsoft.Extensions.Options;
using RetailMedia.Ingestion.Application.Abstractions;
using RetailMedia.Ingestion.Application.Contracts;
using RetailMedia.Ingestion.Domain.Events;

namespace RetailMedia.Ingestion.Application.Validation;

/// <summary>Result of validating one event: either valid (with parsed values) or a rejection.</summary>
/// <param name="Reason">Rejection reason, or <c>null</c> when valid.</param>
/// <param name="Detail">Short detail such as the missing field name.</param>
/// <param name="EventId">Parsed event id (valid events only).</param>
/// <param name="Type">Parsed event type (valid events only).</param>
/// <param name="OccurredAt">Parsed timestamp (valid events only).</param>
public sealed record EventValidationResult(RejectionReason? Reason, string? Detail, Guid EventId, EventType Type, DateTimeOffset OccurredAt)
{
    public bool IsValid => Reason is null;

    public static EventValidationResult Reject(RejectionReason reason, string? detail = null) => new(reason, detail, Guid.Empty, default, default);
}

/// <summary>
/// Implements control "D - Validation" (schema checks) and part of "E - Privacy" (consent).
/// </summary>
/// <remarks>
/// Validation is <b>per event</b>, not per batch: one bad event from an old SDK version must not
/// cause 19 good events to be lost or retried forever. Pure logic, no I/O: trivially unit testable.
/// </remarks>
public sealed class EventValidator(IClock clock, IOptions<IngestionOptions> options)
{
    /// <summary>Validates a single incoming event.</summary>
    /// <param name="incoming">The event as received.</param>
    /// <param name="signedRequest">Whether the request was HMAC-signed (server source).</param>
    public EventValidationResult Validate(IncomingEvent incoming, bool signedRequest)
    {
        var opts = options.Value;

        if (!Guid.TryParse(incoming.EventId, out var eventId) || eventId == Guid.Empty)
        {
            return EventValidationResult.Reject(RejectionReason.InvalidSchema, "eventId must be a non-empty UUID");
        }

        if (!EventTypeNames.TryParse(incoming.Type, out var type))
        {
            return EventValidationResult.Reject(RejectionReason.UnknownEventType, incoming.Type);
        }

        if (incoming.OccurredAt is not { } occurredAt)
        {
            return EventValidationResult.Reject(RejectionReason.InvalidSchema, "occurredAt is required");
        }

        var now = clock.UtcNow;
        if (occurredAt > now + opts.MaxFutureSkew || occurredAt < now - opts.MaxEventAge)
        {
            return EventValidationResult.Reject(RejectionReason.TimestampOutOfRange, occurredAt.ToString("O"));
        }

        if (EventRules.FirstMissingField(type, incoming.CampaignId, incoming.Sku, incoming.OrderId) is { } missing)
        {
            return EventValidationResult.Reject(RejectionReason.MissingRequiredField, missing);
        }

        if (incoming.Quantity is < 0 or > 10_000 || incoming.UnitPrice is < 0)
        {
            return EventValidationResult.Reject(RejectionReason.InvalidSchema, "quantity/unitPrice out of range");
        }

        if (EventRules.RequiresSignedSource(type) && !signedRequest)
        {
            return EventValidationResult.Reject(RejectionReason.UnsignedSourceNotAllowed, type.ToWireName());
        }

        if (opts.RequireConsent && incoming.Consent != true)
        {
            return EventValidationResult.Reject(RejectionReason.ConsentMissing);
        }

        return new EventValidationResult(null, null, eventId, type, occurredAt.ToUniversalTime());
    }
}
