namespace RetailMedia.Ingestion.Domain.Events;

/// <summary>
/// Why a single event inside a batch was not accepted.
/// </summary>
/// <remarks>
/// Rejected events are reported back to the caller (so SDKs do not retry them) and,
/// where useful for debugging, published to the <c>events.dlq</c> topic.
/// </remarks>
public enum RejectionReason
{
    /// <summary>The event did not match the schema (bad UUID, unknown field types).</summary>
    InvalidSchema,

    /// <summary>The event type is not one the platform knows.</summary>
    UnknownEventType,

    /// <summary>A field required for this event type is missing.</summary>
    MissingRequiredField,

    /// <summary>The event timestamp is too far in the future (clock skew) or older than the late-data limit (72 h).</summary>
    TimestampOutOfRange,

    /// <summary>The shopper has not given consent for measurement; the event is dropped at the edge.</summary>
    ConsentMissing,

    /// <summary>The same <c>eventId</c> appears twice in one batch.</summary>
    DuplicateInBatch,

    /// <summary>The event type must come from a signed server source but the request was not signed.</summary>
    UnsignedSourceNotAllowed,
}
