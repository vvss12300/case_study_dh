using System.Text.RegularExpressions;

namespace RetailMedia.Insights.Domain.Common;

/// <summary>
/// Strongly typed retailer identifier (value object).
/// </summary>
/// <remarks>
/// Always taken from the caller's token, never from the request. A dedicated type makes it impossible
/// to pass a campaign id where a tenant id is expected - a cheap guard in a multi-tenant system.
/// </remarks>
public readonly partial record struct TenantId
{
    public string Value { get; }

    /// <exception cref="ArgumentException">Not a 2-40 character lowercase slug.</exception>
    public TenantId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Slug().IsMatch(value))
        {
            throw new ArgumentException("Tenant id must be 2-40 lowercase letters, digits or hyphens.", nameof(value));
        }

        Value = value;
    }

    public override string ToString() => Value;

    [GeneratedRegex("^[a-z0-9][a-z0-9-]{1,39}$")]
    private static partial Regex Slug();
}

/// <summary>Strongly typed campaign identifier (value object).</summary>
public readonly partial record struct CampaignId
{
    public string Value { get; }

    /// <exception cref="ArgumentException">Not 1-64 letters, digits, '-' or '_'.</exception>
    public CampaignId(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Pattern().IsMatch(value))
        {
            throw new ArgumentException("Campaign id must be 1-64 letters, digits, '-' or '_'.", nameof(value));
        }

        Value = value;
    }

    /// <summary>Non-throwing factory for input coming from a URL.</summary>
    public static bool TryCreate(string? value, out CampaignId id)
    {
        id = default;
        if (string.IsNullOrWhiteSpace(value) || !Pattern().IsMatch(value))
        {
            return false;
        }

        id = new CampaignId(value);
        return true;
    }

    public override string ToString() => Value;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex Pattern();
}
