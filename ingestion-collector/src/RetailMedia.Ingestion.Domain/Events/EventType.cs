namespace RetailMedia.Ingestion.Domain.Events;

/// <summary>
/// The kinds of shopper and ad events the collector accepts.
/// </summary>
/// <remarks>
/// The wire names (snake_case) are what SDKs and server integrations send; see
/// <see cref="EventTypeNames"/>. Adding a new metric to the platform starts here:
/// a new event type, one roll-up in the streaming job, one enum value in the Insights API.
/// </remarks>
public enum EventType
{
    /// <summary>A page was viewed (web or app screen).</summary>
    PageView,

    /// <summary>A product detail page was viewed.</summary>
    ProductView,

    /// <summary>A product (SKU) was added to the basket. Drives the click-to-basket metric.</summary>
    AddToCart,

    /// <summary>An order was placed. Billing relevant, so it must come from a signed server source.</summary>
    Order,

    /// <summary>A viewable ad impression (50% of pixels for 1 s). Drives the impressions metric.</summary>
    AdImpression,

    /// <summary>A valid ad click (from the ad server click redirect). Drives the clicks metric.</summary>
    AdClick,
}

/// <summary>
/// Maps between <see cref="EventType"/> and its stable wire name.
/// </summary>
public static class EventTypeNames
{
    private static readonly Dictionary<string, EventType> ByName = new(StringComparer.Ordinal)
    {
        ["page_view"] = EventType.PageView,
        ["product_view"] = EventType.ProductView,
        ["add_to_cart"] = EventType.AddToCart,
        ["order"] = EventType.Order,
        ["ad_impression"] = EventType.AdImpression,
        ["ad_click"] = EventType.AdClick,
    };

    private static readonly Dictionary<EventType, string> ByType = ByName.ToDictionary(kv => kv.Value, kv => kv.Key);

    /// <summary>Parses a wire name such as <c>ad_click</c>. Matching is case-sensitive on purpose: the schema is strict.</summary>
    public static bool TryParse(string? name, out EventType type)
    {
        type = default;
        return name is not null && ByName.TryGetValue(name, out type);
    }

    /// <summary>Returns the wire name for an event type, e.g. <c>add_to_cart</c>.</summary>
    public static string ToWireName(this EventType type) => ByType[type];
}
