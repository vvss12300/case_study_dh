using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Options;
using Npgsql;
using RetailMedia.Insights.Application.Abstractions;
using RetailMedia.Insights.Infrastructure.Caching;
using RetailMedia.Insights.Infrastructure.Databricks;
using RetailMedia.Insights.Infrastructure.InMemory;
using RetailMedia.Insights.Infrastructure.Lakebase;
using RetailMedia.Insights.Infrastructure.Persistence;
using RetailMedia.Insights.Infrastructure.Time;
using StackExchange.Redis;

namespace RetailMedia.Insights.Infrastructure;

/// <summary>Which data adapters to use.</summary>
public enum StorageProvider
{
    /// <summary>Deterministic demo data in memory; no infrastructure needed.</summary>
    InMemory,

    /// <summary>Lakebase for roll-ups and config, Databricks SQL warehouse for archive.</summary>
    Lakebase,
}

/// <summary>Registers adapters for the Application ports.</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Wires ports to adapters based on <c>Storage:Provider</c> and <c>Cache:Provider</c>, and wraps the
    /// repository with the resilience decorator.
    /// </summary>
    public static IServiceCollection AddInsightsInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IClock, SystemClock>();
        services.AddMemoryCache();

        var resilience = configuration.GetSection(ResilienceOptions.SectionName).Get<ResilienceOptions>() ?? new ResilienceOptions();
        var storage = configuration.GetValue("Storage:Provider", StorageProvider.InMemory);

        if (storage == StorageProvider.Lakebase)
        {
            AddLakebase(services, configuration);
        }
        else
        {
            services.AddSingleton<DemoDataStore>();
            services.AddSingleton<IRollupStore>(sp => sp.GetRequiredService<DemoDataStore>());
            services.AddSingleton<IArchiveStore>(sp => sp.GetRequiredService<DemoDataStore>());
            services.AddSingleton<ICampaigns>(sp => sp.GetRequiredService<DemoDataStore>());
            services.AddSingleton<ITenantSettingsProvider>(sp => sp.GetRequiredService<DemoDataStore>());
        }

        // Repository = composite (routes tiers to stores) wrapped by the resilience decorator.
        services.AddSingleton<CompositeInsightRepository>();
        services.AddSingleton<IInsightRepository>(sp => new ResilientInsightRepository(sp.GetRequiredService<CompositeInsightRepository>(), resilience));

        AddCache(services, configuration);
        return services;
    }

    private static void AddLakebase(IServiceCollection services, IConfiguration configuration)
    {
        var lakebase = configuration.GetSection(LakebaseOptions.SectionName).Get<LakebaseOptions>() ?? new LakebaseOptions();
        services.AddSingleton(lakebase);
        services.AddSingleton(_ => new NpgsqlDataSourceBuilder(lakebase.ConnectionString).Build());
        services.AddSingleton<LakebaseStore>();
        services.AddSingleton<IRollupStore>(sp => sp.GetRequiredService<LakebaseStore>());
        services.AddSingleton<ICampaigns>(sp => sp.GetRequiredService<LakebaseStore>());
        services.AddSingleton<ITenantSettingsProvider>(sp => sp.GetRequiredService<LakebaseStore>());

        var databricks = configuration.GetSection(DatabricksSqlOptions.SectionName).Get<DatabricksSqlOptions>() ?? new DatabricksSqlOptions();
        services.AddSingleton(databricks);
        services.AddHttpClient<IArchiveStore, DatabricksSqlArchiveStore>(c => c.Timeout = TimeSpan.FromSeconds(15));

        services.AddHealthChecks().AddCheck("lakebase", new LakebaseHealthCheck(lakebase.ConnectionString), tags: ["ready"]);
    }

    private static void AddCache(IServiceCollection services, IConfiguration configuration)
    {
        var cache = configuration.GetSection(CacheOptions.SectionName).Get<CacheOptions>() ?? new CacheOptions();
        if (cache.Provider == CacheProvider.Redis)
        {
            services.AddSingleton<IConnectionMultiplexer>(_ => ConnectionMultiplexer.Connect(cache.RedisConnectionString));
            services.AddSingleton<IInsightCache, RedisInsightCache>();
        }
        else
        {
            services.AddSingleton<IInsightCache, MemoryInsightCache>();
        }
    }

    /// <summary>Readiness: can we reach the Lakebase replica?</summary>
    private sealed class LakebaseHealthCheck(string connectionString) : IHealthCheck
    {
        public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
        {
            try
            {
                await using var connection = new NpgsqlConnection(connectionString);
                await connection.OpenAsync(cancellationToken);
                await using var cmd = new NpgsqlCommand("SELECT 1", connection);
                await cmd.ExecuteScalarAsync(cancellationToken);
                return HealthCheckResult.Healthy();
            }
            catch (Exception ex) when (ex is NpgsqlException or TimeoutException or InvalidOperationException)
            {
                return HealthCheckResult.Unhealthy("Lakebase unreachable", ex);
            }
        }
    }
}
