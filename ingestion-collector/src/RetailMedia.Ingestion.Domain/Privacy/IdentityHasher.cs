using System.Security.Cryptography;
using System.Text;

namespace RetailMedia.Ingestion.Domain.Privacy;

/// <summary>
/// Pseudonymises identifiers (user id, device id) before they leave the collector.
/// </summary>
/// <remarks>
/// <para>
/// HMAC-SHA256 with a <b>per-tenant salt</b> is used instead of a plain hash so that:
/// </para>
/// <list type="bullet">
/// <item>the same shopper at two retailers gets two unrelated ids (no cross-tenant joins);</item>
/// <item>ids cannot be reversed with a dictionary attack without the salt;</item>
/// <item>deleting the salt when a retailer leaves makes every stored id meaningless (crypto-shredding).</item>
/// </list>
/// <para>The output is truncated to 128 bits (32 hex chars): plenty for uniqueness, smaller on the wire.</para>
/// </remarks>
public static class IdentityHasher
{
    /// <summary>Returns the salted hash of <paramref name="identifier"/>, or <c>null</c> for an empty input.</summary>
    /// <param name="salt">The tenant's salt.</param>
    /// <param name="identifier">Raw identifier from the retailer or device.</param>
    public static string? Hash(ReadOnlySpan<byte> salt, string? identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier))
        {
            return null;
        }

        Span<byte> mac = stackalloc byte[32];
        HMACSHA256.HashData(salt, Encoding.UTF8.GetBytes(identifier.Trim()), mac);
        return Convert.ToHexStringLower(mac[..16]);
    }
}
