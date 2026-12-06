namespace RetailMedia.Ingestion.Domain.Tenancy;

/// <summary>
/// What the collector needs to know about a retailer to accept its events.
/// </summary>
/// <remarks>
/// In production this comes from the tenant configuration table in Lakebase, with secrets
/// (salt, signing secret) held in AWS Secrets Manager; it is cached in the collector.
/// </remarks>
/// <param name="TenantId">The retailer.</param>
/// <param name="DisplayName">Human readable name, for logs only.</param>
/// <param name="AllowedOrigins">Browser origins allowed to use the tenant's public write key.</param>
/// <param name="HashSalt">Per-tenant salt for pseudonymising user and device ids. Rotating or deleting it crypto-shreds the ids.</param>
/// <param name="SigningSecret">Shared secret for HMAC-signed server-to-server requests.</param>
/// <param name="IsActive">Suspended tenants are rejected at authentication.</param>
public sealed record TenantProfile(
    TenantId TenantId,
    string DisplayName,
    IReadOnlySet<string> AllowedOrigins,
    byte[] HashSalt,
    byte[] SigningSecret,
    bool IsActive)
{
    /// <summary>
    /// True if a browser request from <paramref name="origin"/> may use this tenant's write key.
    /// Server requests (no Origin header) are checked by signature instead.
    /// </summary>
    public bool AllowsOrigin(string origin) => AllowedOrigins.Contains(origin.TrimEnd('/'));
}
