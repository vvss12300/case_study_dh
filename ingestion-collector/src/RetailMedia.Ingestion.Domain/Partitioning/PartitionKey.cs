using RetailMedia.Ingestion.Domain.Tenancy;

namespace RetailMedia.Ingestion.Domain.Partitioning;

/// <summary>
/// The Kafka message key for an event: <c>tenant + shopper</c>.
/// </summary>
/// <remarks>
/// <para>Why this key (see the "Partitioning event streams" section of the design):</para>
/// <list type="bullet">
/// <item><b>Ordering per shopper</b> - all events of one shopper land on one partition, so the
/// sessionization and click-to-basket jobs see them in order and keep state local.</item>
/// <item><b>No hot partitions</b> - a big retailer spreads across all partitions because the
/// shopper part varies. Campaign is deliberately <i>not</i> in the key: one huge campaign
/// would otherwise overload one partition. Campaign roll-ups happen in storage.</item>
/// <item><b>Fallback</b> - no user id: use the device id; neither: a random key, and the event
/// is marked unattributable (it still counts for impressions, not for click-to-basket).</item>
/// </list>
/// </remarks>
/// <param name="Value">The key string written to Kafka.</param>
/// <param name="Attributable">False when no shopper identity was available.</param>
public readonly record struct PartitionKey(string Value, bool Attributable)
{
    /// <summary>Builds the key from the hashed identities, falling back as described above.</summary>
    /// <param name="tenant">The retailer.</param>
    /// <param name="hashedUserId">Hashed retailer user id, preferred.</param>
    /// <param name="hashedDeviceId">Hashed device id, the fallback.</param>
    public static PartitionKey For(TenantId tenant, string? hashedUserId, string? hashedDeviceId)
    {
        if (!string.IsNullOrEmpty(hashedUserId))
        {
            return new($"{tenant.Value}:u:{hashedUserId}", Attributable: true);
        }

        if (!string.IsNullOrEmpty(hashedDeviceId))
        {
            return new($"{tenant.Value}:d:{hashedDeviceId}", Attributable: true);
        }

        return new($"{tenant.Value}:r:{Guid.NewGuid():N}", Attributable: false);
    }
}
