using Microsoft.Extensions.DependencyInjection;
using RetailMedia.Ingestion.Application.Authentication;
using RetailMedia.Ingestion.Application.Diagnostics;
using RetailMedia.Ingestion.Application.Ingestion;
using RetailMedia.Ingestion.Application.Validation;

namespace RetailMedia.Ingestion.Application;

/// <summary>Registers the Application layer (use cases and pure services).</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Adds use cases. Ports (<c>IEventPublisher</c>, <c>ITenantDirectory</c>...) are registered by Infrastructure.
    /// </summary>
    public static IServiceCollection AddIngestionApplication(this IServiceCollection services)
    {
        services.AddOptions<IngestionOptions>()
            .BindConfiguration(IngestionOptions.SectionName)
            .ValidateDataAnnotations()
            .ValidateOnStart();

        services.AddMetrics();
        services.AddSingleton<IngestionTelemetry>();
        services.AddSingleton<EventValidator>();
        services.AddSingleton<SourceAuthenticator>();
        services.AddSingleton<IngestEventBatchHandler>();
        return services;
    }
}
