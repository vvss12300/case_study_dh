using System.Data;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;
using NpgsqlTypes;
using RetailMedia.Insights.Application.Abstractions;
using RetailMedia.Insights.Domain.Common;
using RetailMedia.Insights.Domain.Querying;
using RetailMedia.Insights.Domain.Rollups;
using RetailMedia.Insights.Domain.Sketches;
using RetailMedia.Insights.Infrastructure.Persistence;

namespace RetailMedia.Insights.Infrastructure.Lakebase;

/// <summary>Bound from the <c>Lakebase</c> configuration section.</summary>
public sealed class LakebaseOptions
{
    public const string SectionName = "Lakebase";

    /// <summary>
    /// Connection string to the Lakebase (Postgres) <b>read replica</b> endpoint. Credentials come from
    /// Secrets Manager / an OAuth token, never from appsettings in production.
    /// </summary>
    public string ConnectionString { get; set; } = "";

    /// <summary>Server-side statement timeout in seconds.</summary>
    public int CommandTimeoutSeconds { get; set; } = 2;

    /// <summary>How long tenant settings (time zone, last final day) are cached in memory.</summary>
    public TimeSpan SettingsCacheDuration { get; set; } = TimeSpan.FromMinutes(1);
}

/// <summary>
/// Lakebase (managed Postgres) adapter for roll-up rows, campaign ownership and tenant settings.
/// </summary>
/// <remarks>
/// <para><b>Tenant isolation, second line.</b> Every query runs in a transaction that first sets
/// <c>app.tenant_id</c> (transaction-local). Row-level security policies on every table filter on it
/// (see <c>db/lakebase-schema.sql</c>), so even a bug that forgot the <c>tenant_id</c> predicate could not
/// return another tenant's rows. The explicit predicate is still there so the primary key is used.</para>
/// <para><b>Performance.</b> Primary key is <c>(tenant_id, campaign_id, metric, time)</c>, so each read is a
/// short key-range scan returning at most a few hundred rows. Reads go to replicas; the roll-up job writes
/// to the primary.</para>
/// </remarks>
public sealed class LakebaseStore(NpgsqlDataSource dataSource, IMemoryCache memoryCache, LakebaseOptions options)
    : IRollupStore, ICampaigns, ITenantSettingsProvider
{
    public async Task<IReadOnlyList<RollupRow>> GetRollupsAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        var (sql, from, to) = segment.Tier switch
        {
            DataTier.Minute => (Sql.Minute, (object)segment.FromUtc, (object)segment.ToUtc),
            DataTier.Hour => (Sql.Hour, segment.FromUtc, segment.ToUtc),
            DataTier.Day => (Sql.Day, segment.FromDay!.Value, segment.ToDay!.Value),
            _ => throw new ArgumentOutOfRangeException(nameof(segment), segment.Tier, "Not a Lakebase tier."),
        };

        return await InTenantTransactionAsync(tenant, async (connection, tx) =>
        {
            await using var cmd = new NpgsqlCommand(sql, connection, tx) { CommandTimeout = options.CommandTimeoutSeconds };
            cmd.Parameters.AddWithValue(tenant.Value);
            cmd.Parameters.AddWithValue(campaign.Value);
            cmd.Parameters.AddWithValue(metric.ToStorageName());
            cmd.Parameters.AddWithValue(from);
            cmd.Parameters.AddWithValue(to);

            var rows = new List<RollupRow>();
            await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.SequentialAccess, cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                // Column order is fixed by the SQL below: bucket, events, hll, bitmap, updated_at.
                var bucket = await reader.GetFieldValueAsync<DateTimeOffset>(0, cancellationToken);
                var events = reader.GetInt64(1);
                var hll = HyperLogLog.FromBytes(await reader.GetFieldValueAsync<byte[]>(2, cancellationToken));
                var bitmap = await reader.IsDBNullAsync(3, cancellationToken)
                    ? null
                    : CustomerBitmap.FromBytes(await reader.GetFieldValueAsync<byte[]>(3, cancellationToken));
                var updatedAt = await reader.GetFieldValueAsync<DateTimeOffset>(4, cancellationToken);
                rows.Add(new RollupRow(segment.Tier, bucket, events, hll, bitmap, updatedAt));
            }

            return (IReadOnlyList<RollupRow>)rows;
        }, cancellationToken);
    }

    public Task<bool> OwnedByAsync(TenantId tenant, CampaignId campaign, CancellationToken cancellationToken) =>
        InTenantTransactionAsync(tenant, async (connection, tx) =>
        {
            await using var cmd = new NpgsqlCommand(Sql.CampaignOwned, connection, tx) { CommandTimeout = options.CommandTimeoutSeconds };
            cmd.Parameters.AddWithValue(tenant.Value);
            cmd.Parameters.AddWithValue(campaign.Value);
            return await cmd.ExecuteScalarAsync(cancellationToken) is not null;
        }, cancellationToken);

    public async Task<TenantSettings> GetAsync(TenantId tenant, CancellationToken cancellationToken)
    {
        return await memoryCache.GetOrCreateAsync($"tenant-settings:{tenant}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = options.SettingsCacheDuration;
            return await InTenantTransactionAsync(tenant, async (connection, tx) =>
            {
                await using var cmd = new NpgsqlCommand(Sql.TenantSettings, connection, tx) { CommandTimeout = options.CommandTimeoutSeconds };
                cmd.Parameters.AddWithValue(tenant.Value);
                await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
                if (!await reader.ReadAsync(cancellationToken))
                {
                    throw new KeyNotFoundException($"Unknown tenant '{tenant}'.");
                }

                var zone = TimeZoneInfo.FindSystemTimeZoneById(reader.GetString(0));
                var lastFinal = await reader.GetFieldValueAsync<DateOnly>(1, cancellationToken);
                return new TenantSettings(zone, lastFinal);
            }, cancellationToken);
        }) ?? throw new KeyNotFoundException($"Unknown tenant '{tenant}'.");
    }

    /// <summary>Opens a connection, starts a read-only transaction and sets the RLS tenant before running <paramref name="work"/>.</summary>
    private async Task<T> InTenantTransactionAsync<T>(TenantId tenant, Func<NpgsqlConnection, NpgsqlTransaction, Task<T>> work, CancellationToken cancellationToken)
    {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken);
        await using var tx = await connection.BeginTransactionAsync(IsolationLevel.ReadCommitted, cancellationToken);

        await using (var readOnly = new NpgsqlCommand("SET TRANSACTION READ ONLY", connection, tx))
        {
            await readOnly.ExecuteNonQueryAsync(cancellationToken);
        }

        // is_local = true: the setting dies with the transaction, so a pooled connection never carries
        // one tenant's id into another tenant's request.
        await using (var set = new NpgsqlCommand("SELECT set_config('app.tenant_id', $1, true)", connection, tx))
        {
            set.Parameters.Add(new NpgsqlParameter { Value = tenant.Value, NpgsqlDbType = NpgsqlDbType.Text });
            await set.ExecuteNonQueryAsync(cancellationToken);
        }

        var result = await work(connection, tx);
        await tx.CommitAsync(cancellationToken);
        return result;
    }

    /// <summary>SQL kept in one place; positional parameters ($1..$5) are always bound, never concatenated.</summary>
    private static class Sql
    {
        public const string Minute = """
            SELECT minute, events, hll, NULL::bytea, updated_at
            FROM campaign_minute
            WHERE tenant_id = $1 AND campaign_id = $2 AND metric = $3 AND minute >= $4 AND minute < $5
            ORDER BY minute
            """;

        public const string Hour = """
            SELECT hour, events, hll, NULL::bytea, updated_at
            FROM campaign_hour
            WHERE tenant_id = $1 AND campaign_id = $2 AND metric = $3 AND hour >= $4 AND hour < $5
            ORDER BY hour
            """;

        public const string Day = """
            SELECT day_start_utc, events, hll, bitmap, updated_at
            FROM campaign_day
            WHERE tenant_id = $1 AND campaign_id = $2 AND metric = $3 AND day BETWEEN $4 AND $5
            ORDER BY day
            """;

        public const string CampaignOwned = "SELECT 1 FROM campaigns WHERE tenant_id = $1 AND campaign_id = $2";

        public const string TenantSettings = """
            SELECT t.time_zone, COALESCE(r.last_final_day, CURRENT_DATE - 2)
            FROM tenant_config t
            LEFT JOIN reconcile_status r ON r.tenant_id = t.tenant_id
            WHERE t.tenant_id = $1
            """;
    }
}
