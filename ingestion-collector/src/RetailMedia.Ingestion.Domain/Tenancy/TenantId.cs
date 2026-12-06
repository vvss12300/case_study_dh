using System.Text.RegularExpressions;

namespace RetailMedia.Ingestion.Domain.Tenancy;

/// <summary>
/// Strongly typed retailer identifier (value object).
/// </summary>
/// <remarks>
/// Using a dedicated type instead of <c>string</c> stops a campaign id or user id from being
/// passed where a tenant id is expected - a cheap guard for a multi-tenant system.
/// The tenant id is always taken from credentials (write key or token), never from a payload.
/// </remarks>
public readonly partial record struct TenantId
{
    /// <summary>The raw identifier, e.g. <c>acme</c>.</summary>
    public string Value { get; }

    /// <summary>Creates a tenant id after checking it is a short, lowercase slug.</summary>
    /// <exception cref="ArgumentException">The value is not a valid slug.</exception>
    public TenantId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Slug().IsMatch(value))
        {
            throw new ArgumentException("Tenant id must be 2-40 lowercase letters, digits or hyphens.", nameof(value));
        }

        Value = value;
    }

    /// <inheritdoc />
    public override string ToString() => Value;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,39}$")]
    private static partial Regex Slug();
}
