using RetailMedia.Insights.Application.Abstractions;
using RetailMedia.Insights.Domain.Common;
using RetailMedia.Insights.Domain.Querying;
using RetailMedia.Insights.Domain.Rollups;

namespace RetailMedia.Insights.Infrastructure.Persistence;

/// <summary>Store of pre-aggregated minute/hour/day rows (Lakebase in production).</summary>
public interface IRollupStore
{
    Task<IReadOnlyList<RollupRow>> GetRollupsAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, CancellationToken cancellationToken);
}

/// <summary>Store for archived ranges (Delta gold via the Databricks SQL warehouse in production).</summary>
public interface IArchiveStore
{
    Task<ArchiveResult> CountExactAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, Granularity granularity, CancellationToken cancellationToken);
}

/// <summary>
/// The single <see cref="IInsightRepository"/> the use case sees. Routes each request to the store that
/// holds that tier, so the Application layer never knows there are two databases.
/// </summary>
public sealed class CompositeInsightRepository(IRollupStore rollups, IArchiveStore archive) : IInsightRepository
{
    public Task<IReadOnlyList<RollupRow>> GetRollupsAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        return segment.Tier == DataTier.Warehouse
            ? throw new InvalidOperationException("Warehouse segments are answered by CountExactAsync.")
            : rollups.GetRollupsAsync(tenant, metric, campaign, segment, cancellationToken);
    }

    public Task<ArchiveResult> CountExactAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, Granularity granularity, CancellationToken cancellationToken) =>
        archive.CountExactAsync(tenant, metric, campaign, segment, granularity, cancellationToken);
}
