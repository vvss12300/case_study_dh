namespace RetailMedia.Insights.Domain.Common;

/// <summary>
/// The three insights the API serves. All three share the same tables and code; only the
/// <c>metric</c> column differs, so adding a metric is one enum value plus one roll-up.
/// </summary>
public enum Metric
{
    /// <summary>Customers with at least one valid ad click.</summary>
    Clicks,

    /// <summary>Customers who saw a viewable impression (50% of pixels for 1 s).</summary>
    Impressions,

    /// <summary>Customers who added a promoted SKU to the basket within the attribution window after a click.</summary>
    ClickToBasket,
}

/// <summary>Maps metrics to the value stored in the <c>metric</c> column of the roll-up tables.</summary>
public static class MetricStorage
{
    /// <summary>Storage name, e.g. <c>click_to_basket</c>.</summary>
    public static string ToStorageName(this Metric metric) => metric switch
    {
        Metric.Clicks => "click",
        Metric.Impressions => "impression",
        Metric.ClickToBasket => "click_to_basket",
        _ => throw new ArgumentOutOfRangeException(nameof(metric), metric, null),
    };
}
