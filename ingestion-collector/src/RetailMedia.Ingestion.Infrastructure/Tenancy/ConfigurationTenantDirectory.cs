using System.Collections.Frozen;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using RetailMedia.Ingestion.Application.Abstractions;
using RetailMedia.Ingestion.Domain.Tenancy;

namespace RetailMedia.Ingestion.Infrastructure.Tenancy;

/// <summary>One tenant entry in configuration.</summary>
public sealed class TenantConfig
{
    public string TenantId { get; set; } = "";
    public string DisplayName { get; set; } = "";

    /// <summary>Public write key embedded in the retailer's SDK snippet.</summary>
    public string WriteKey { get; set; } = "";

    public List<string> AllowedOrigins { get; set; } = [];

    /// <summary>Base64 salt for id hashing. In production: AWS Secrets Manager.</summary>
    public string HashSaltBase64 { get; set; } = "";

    /// <summary>Base64 HMAC secret for server integrations. In production: AWS Secrets Manager.</summary>
    public string SigningSecretBase64 { get; set; } = "";

    public bool IsActive { get; set; } = true;
}

/// <summary>Bound from the <c>Tenants</c> configuration section.</summary>
public sealed class TenantDirectoryOptions
{
    public const string SectionName = "Tenants";
    public List<TenantConfig> Items { get; set; } = [];
}

/// <summary>
/// Tenant directory backed by configuration - the local/dev adapter for <see cref="ITenantDirectory"/>.
/// </summary>
/// <remarks>
/// <para>
/// Production replaces this with an adapter that reads the tenant config table in Lakebase and the
/// secrets from AWS Secrets Manager, cached in memory for a minute. Because the use cases depend only
/// on <see cref="ITenantDirectory"/>, that swap touches no business logic.
/// </para>
/// <para>
/// Write keys are indexed by their SHA-256 hash, so the plain keys are not kept in a lookup structure
/// and a lookup does not short-circuit on a matching prefix.
/// </para>
/// </remarks>
public sealed class ConfigurationTenantDirectory : ITenantDirectory
{
    private readonly FrozenDictionary<string, TenantProfile> _byKeyHash;

    public ConfigurationTenantDirectory(IOptions<TenantDirectoryOptions> options)
    {
        _byKeyHash = options.Value.Items.ToFrozenDictionary(
            t => HashKey(t.WriteKey),
            t => new TenantProfile(
                new TenantId(t.TenantId),
                t.DisplayName,
                t.AllowedOrigins.Select(o => o.TrimEnd('/')).ToHashSet(StringComparer.OrdinalIgnoreCase),
                Convert.FromBase64String(t.HashSaltBase64),
                Convert.FromBase64String(t.SigningSecretBase64),
                t.IsActive),
            StringComparer.Ordinal);
    }

    /// <inheritdoc />
    public ValueTask<TenantProfile?> FindByWriteKeyAsync(string writeKey, CancellationToken cancellationToken) =>
        ValueTask.FromResult(_byKeyHash.GetValueOrDefault(HashKey(writeKey)));

    private static string HashKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)));
}
