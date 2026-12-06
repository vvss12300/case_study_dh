using System.Threading.RateLimiting;

namespace RetailMedia.Ingestion.Api.Endpoints;

/// <summary>
/// Per-tenant rate limiting inside the collector.
/// </summary>
/// <remarks>
/// The first line of defence is the WAF (per-IP rate limits, bot control) at CloudFront. This in-process
/// limiter is a second line that protects the shared pool from one tenant's runaway integration
/// ("noisy neighbour"). It is partitioned by write key, so tenants never share a budget.
/// Limits are per pod; with N pods the effective limit is N times higher, which is acceptable for a
/// safety net. Kafka client quotas give a cluster-wide limit per tenant.
/// </remarks>
public static class RateLimiting
{
    /// <summary>Name of the per-tenant policy.</summary>
    public const string PerTenantPolicy = "per-tenant";

    /// <summary>Registers the limiter. Values come from <c>RateLimiting:PermitsPerSecond</c>.</summary>
    public static IServiceCollection AddPerTenantRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var permits = configuration.GetValue("RateLimiting:PermitsPerSecond", 2_000);
        services.AddRateLimiter(options =>
        {
            options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            options.AddPolicy(PerTenantPolicy, http =>
                RateLimitPartition.GetTokenBucketLimiter(
                    partitionKey: http.Request.Headers[CollectEndpoints.WriteKeyHeader].ToString(),
                    factory: _ => new TokenBucketRateLimiterOptions
                    {
                        TokenLimit = permits,
                        TokensPerPeriod = permits,
                        ReplenishmentPeriod = TimeSpan.FromSeconds(1),
                        QueueLimit = 0,
                        AutoReplenishment = true,
                    }));
        });
        return services;
    }
}

/// <summary>
/// CORS for browser SDKs.
/// </summary>
/// <remarks>
/// The preflight allows any origin because the allow list is <b>per tenant</b> and only known after the
/// write key is resolved; the real origin check happens in <c>SourceAuthenticator</c>. No cookies or
/// credentials are accepted, so a permissive preflight does not expose anything.
/// </remarks>
public static class Cors
{
    /// <summary>Name of the CORS policy for SDK traffic.</summary>
    public const string SdkPolicy = "sdk";

    public static IServiceCollection AddSdkCors(this IServiceCollection services) =>
        services.AddCors(o => o.AddPolicy(SdkPolicy, p => p
            .SetIsOriginAllowed(_ => true)
            .WithMethods("POST")
            .WithHeaders("Content-Type", CollectEndpoints.WriteKeyHeader)
            .SetPreflightMaxAge(TimeSpan.FromHours(1))));
}
