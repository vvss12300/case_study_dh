using System.ComponentModel.DataAnnotations;

namespace RetailMedia.Ingestion.Application;

/// <summary>
/// Tunable limits for the ingestion use case. Bound from the <c>Ingestion</c> configuration section.
/// </summary>
public sealed class IngestionOptions
{
    /// <summary>Configuration section name.</summary>
    public const string SectionName = "Ingestion";

    /// <summary>Maximum events per request. SDKs send 20; the limit protects the collector from abuse.</summary>
    [Range(1, 10_000)]
    public int MaxEventsPerBatch { get; set; } = 500;

    /// <summary>Maximum request body size in bytes (also enforced by Kestrel and the WAF).</summary>
    [Range(1_024, 10 * 1024 * 1024)]
    public int MaxBodyBytes { get; set; } = 1024 * 1024;

    /// <summary>How far in the future an event timestamp may be (device clock skew).</summary>
    public TimeSpan MaxFutureSkew { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Oldest event accepted. Matches the design: events up to 72 h late (offline phones) are
    /// accepted and counted in the nightly final numbers via <c>events.late</c>.
    /// </summary>
    public TimeSpan MaxEventAge { get; set; } = TimeSpan.FromHours(72);

    /// <summary>Reject events that do not carry <c>consent=true</c>.</summary>
    public bool RequireConsent { get; set; } = true;

    /// <summary>Allowed difference between the signature timestamp and now (replay protection for signed requests).</summary>
    public TimeSpan SignatureTolerance { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Value of the <c>Retry-After</c> header when the broker is unavailable.</summary>
    [Range(1, 300)]
    public int RetryAfterSeconds { get; set; } = 2;
}
