using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Options;
using RetailMedia.Ingestion.Application.Abstractions;
using RetailMedia.Ingestion.Domain.Tenancy;

namespace RetailMedia.Ingestion.Application.Authentication;

/// <summary>
/// Credentials extracted from an HTTP request by the API layer.
/// </summary>
/// <param name="WriteKey">Per-tenant write key (<c>X-Write-Key</c> header).</param>
/// <param name="Origin">Browser <c>Origin</c> header; absent for server-to-server calls.</param>
/// <param name="Signature">HMAC signature (<c>X-Signature: sha256=&lt;hex&gt;</c>) for server sources.</param>
/// <param name="Timestamp">Unix seconds the signature was made at (<c>X-Timestamp</c>).</param>
/// <param name="Body">Raw request body: the HMAC is computed over the exact bytes received.</param>
public sealed record SourceCredentials(string? WriteKey, string? Origin, string? Signature, string? Timestamp, ReadOnlyMemory<byte> Body);

/// <summary>Outcome of authenticating a request.</summary>
/// <param name="Tenant">The authenticated tenant, or <c>null</c> on failure.</param>
/// <param name="Signed">True if the request carried a valid HMAC signature (server source).</param>
/// <param name="Failure">Internal failure reason, logged but <b>never</b> returned to the caller.</param>
public sealed record AuthenticationResult(TenantProfile? Tenant, bool Signed, string? Failure)
{
    public bool Succeeded => Tenant is not null;

    public static AuthenticationResult Fail(string reason) => new(null, false, reason);
}

/// <summary>
/// Implements control "C - Authentication" of the ingest security model.
/// </summary>
/// <remarks>
/// <list type="number">
/// <item>The write key identifies the tenant. It is the <b>only</b> source of the tenant id.</item>
/// <item>Browser / app requests: the <c>Origin</c> must be in the tenant's allow list.
/// (A write key is public, so this only stops casual reuse; WAF bot rules and rate limits do the rest.)</item>
/// <item>Server requests (ad server, commerce): must carry an HMAC-SHA256 signature over
/// <c>"{timestamp}.{body}"</c> made with the tenant's signing secret, within a 5 minute window
/// to stop replays. Only signed requests may send billing-relevant events (orders).</item>
/// </list>
/// Every failure returns the same generic message to the caller so keys cannot be probed.
/// </remarks>
public sealed class SourceAuthenticator(ITenantDirectory tenants, IClock clock, IOptions<IngestionOptions> options)
{
    private const string SignaturePrefix = "sha256=";

    /// <summary>Authenticates the request and resolves the tenant.</summary>
    public async ValueTask<AuthenticationResult> AuthenticateAsync(SourceCredentials credentials, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(credentials.WriteKey))
        {
            return AuthenticationResult.Fail("missing write key");
        }

        var tenant = await tenants.FindByWriteKeyAsync(credentials.WriteKey, cancellationToken);
        if (tenant is null)
        {
            return AuthenticationResult.Fail("unknown write key");
        }

        if (!tenant.IsActive)
        {
            return AuthenticationResult.Fail($"tenant {tenant.TenantId} is suspended");
        }

        if (!string.IsNullOrEmpty(credentials.Signature))
        {
            return VerifySignature(tenant, credentials)
                ? new AuthenticationResult(tenant, Signed: true, null)
                : AuthenticationResult.Fail("bad or expired signature");
        }

        if (string.IsNullOrEmpty(credentials.Origin) || !tenant.AllowsOrigin(credentials.Origin))
        {
            return AuthenticationResult.Fail($"origin '{credentials.Origin}' not allowed");
        }

        return new AuthenticationResult(tenant, Signed: false, null);
    }

    private bool VerifySignature(TenantProfile tenant, SourceCredentials credentials)
    {
        if (!long.TryParse(credentials.Timestamp, NumberStyles.None, CultureInfo.InvariantCulture, out var unixSeconds))
        {
            return false;
        }

        var signedAt = DateTimeOffset.FromUnixTimeSeconds(unixSeconds);
        if ((clock.UtcNow - signedAt).Duration() > options.Value.SignatureTolerance)
        {
            return false;
        }

        var signature = credentials.Signature!;
        if (!signature.StartsWith(SignaturePrefix, StringComparison.Ordinal))
        {
            return false;
        }

        byte[] provided;
        try
        {
            provided = Convert.FromHexString(signature.AsSpan(SignaturePrefix.Length));
        }
        catch (FormatException)
        {
            return false;
        }

        var expected = ComputeSignature(tenant.SigningSecret, credentials.Timestamp!, credentials.Body.Span);

        // Constant-time comparison: timing must not reveal how many bytes matched.
        return CryptographicOperations.FixedTimeEquals(provided, expected);
    }

    /// <summary>
    /// Computes the HMAC a server integration must send. Public so SDKs/tests use the exact same algorithm.
    /// </summary>
    public static byte[] ComputeSignature(byte[] secret, string timestamp, ReadOnlySpan<byte> body)
    {
        var prefix = Encoding.UTF8.GetBytes(timestamp + ".");
        var payload = new byte[prefix.Length + body.Length];
        prefix.CopyTo(payload, 0);
        body.CopyTo(payload.AsSpan(prefix.Length));
        return HMACSHA256.HashData(secret, payload);
    }
}
