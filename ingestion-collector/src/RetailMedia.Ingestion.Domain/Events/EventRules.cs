namespace RetailMedia.Ingestion.Domain.Events;

/// <summary>
/// Business invariants per event type: which fields each type must carry and
/// which types may only come from authenticated (HMAC-signed) server sources.
/// </summary>
/// <remarks>
/// Kept in the Domain layer because these rules describe the business, not the transport:
/// they hold whether the event arrived over HTTP, from a file replay or from a test.
/// </remarks>
public static class EventRules
{
    /// <summary>
    /// Returns the name of the first missing required field for the event type, or <c>null</c> when complete.
    /// </summary>
    /// <param name="type">The event type.</param>
    /// <param name="campaignId">Campaign the ad event belongs to.</param>
    /// <param name="sku">Product SKU.</param>
    /// <param name="orderId">Order identifier.</param>
    public static string? FirstMissingField(EventType type, string? campaignId, string? sku, string? orderId) => type switch
    {
        EventType.AdImpression or EventType.AdClick when string.IsNullOrWhiteSpace(campaignId) => "campaignId",
        EventType.AddToCart or EventType.ProductView when string.IsNullOrWhiteSpace(sku) => "sku",
        EventType.Order when string.IsNullOrWhiteSpace(orderId) => "orderId",
        _ => null,
    };

    /// <summary>
    /// Orders feed billing, so they are accepted only from server integrations that sign the request.
    /// A browser write key is public (it ships in page JavaScript), so it can never be trusted for money.
    /// </summary>
    public static bool RequiresSignedSource(EventType type) => type == EventType.Order;
}
