using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using RetailMedia.Insights.Application.Common;
using RetailMedia.Insights.Application.Insights;
using RetailMedia.Insights.Domain.Querying;

namespace RetailMedia.Insights.Application;

/// <summary>Registers the Application layer: the use case and the pure domain services it uses.</summary>
public static class DependencyInjection
{
    /// <summary>Ports (repository, cache, campaigns...) are registered by Infrastructure.</summary>
    public static IServiceCollection AddInsightsApplication(this IServiceCollection services)
    {
        services.AddOptions<InsightsOptions>()
            .BindConfiguration(InsightsOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddMetrics();
        services.AddSingleton<InsightsTelemetry>();
        services.AddSingleton<SingleFlight<InsightResponse>>();
        services.AddSingleton<IQueryPlanner>(sp => new QueryPlanner(sp.GetRequiredService<IOptions<InsightsOptions>>().Value.Retention));
        services.AddScoped<IInsightService, InsightService>();
        return services;
    }
}
