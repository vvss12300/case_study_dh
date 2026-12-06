using Npgsql;
using Polly;
using Polly.Retry;
using Polly.Timeout;
using RetailMedia.Insights.Application.Abstractions;
using RetailMedia.Insights.Domain.Common;
using RetailMedia.Insights.Domain.Querying;
using RetailMedia.Insights.Domain.Rollups;

namespace RetailMedia.Insights.Infrastructure.Persistence;

/// <summary>Timeouts and retries for store reads. Bound from <c>Resilience</c>.</summary>
public sealed class ResilienceOptions
{
    public const string SectionName = "Resilience";

    /// <summary>Per-attempt timeout for Lakebase reads (well inside the 150 ms p99 budget on a healthy store).</summary>
    public TimeSpan RollupAttemptTimeout { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>Per-attempt timeout for SQL warehouse reads (p99 target ~800 ms).</summary>
    public TimeSpan ArchiveAttemptTimeout { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>Retries after the first attempt. Safe because every call is a read.</summary>
    public int MaxRetries { get; set; } = 2;
}

/// <summary>
/// Decorator that adds timeouts and retries around any <see cref="IInsightRepository"/>, then turns
/// exhausted failures into <see cref="DataSourceUnavailableException"/> (served as stale, or HTTP 503).
/// </summary>
/// <remarks>
/// Decorator pattern: resilience is a cross-cutting concern, so it wraps the adapters instead of being
/// copied into each one. "Timeouts, retries on reads only" per the design.
/// </remarks>
public sealed class ResilientInsightRepository : IInsightRepository
{
    private readonly IInsightRepository _inner;
    private readonly ResiliencePipeline _rollupPipeline;
    private readonly ResiliencePipeline _archivePipeline;

    public ResilientInsightRepository(IInsightRepository inner, ResilienceOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        _inner = inner;
        _rollupPipeline = Build(options.RollupAttemptTimeout, options.MaxRetries);
        _archivePipeline = Build(options.ArchiveAttemptTimeout, options.MaxRetries);
    }

    public Task<IReadOnlyList<RollupRow>> GetRollupsAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, CancellationToken cancellationToken) =>
        ExecuteAsync(_rollupPipeline, ct => _inner.GetRollupsAsync(tenant, metric, campaign, segment, ct), cancellationToken);

    public Task<ArchiveResult> CountExactAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, Granularity granularity, CancellationToken cancellationToken) =>
        ExecuteAsync(_archivePipeline, ct => _inner.CountExactAsync(tenant, metric, campaign, segment, granularity, ct), cancellationToken);

    private static async Task<T> ExecuteAsync<T>(ResiliencePipeline pipeline, Func<CancellationToken, Task<T>> action, CancellationToken cancellationToken)
    {
        try
        {
            return await pipeline.ExecuteAsync(async ct => await action(ct), cancellationToken);
        }
        catch (Exception ex) when (IsTransient(ex) && !cancellationToken.IsCancellationRequested)
        {
            throw new DataSourceUnavailableException("Insight store unavailable after retries.", ex);
        }
    }

    private static ResiliencePipeline Build(TimeSpan attemptTimeout, int retries) => new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = retries,
            BackoffType = DelayBackoffType.Exponential,
            Delay = TimeSpan.FromMilliseconds(25),
            UseJitter = true,
            ShouldHandle = new PredicateBuilder().Handle<Exception>(IsTransient),
        })
        .AddTimeout(attemptTimeout)
        .Build();

    private static bool IsTransient(Exception ex) => ex switch
    {
        TimeoutRejectedException => true,
        NpgsqlException npg => npg.IsTransient,
        HttpRequestException => true,
        TimeoutException => true,
        DataSourceUnavailableException => true,
        _ => false,
    };
}
