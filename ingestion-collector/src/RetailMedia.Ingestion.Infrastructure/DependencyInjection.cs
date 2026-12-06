using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using RetailMedia.Ingestion.Application.Abstractions;
using RetailMedia.Ingestion.Infrastructure.Kafka;
using RetailMedia.Ingestion.Infrastructure.Spool;
using RetailMedia.Ingestion.Infrastructure.Tenancy;
using RetailMedia.Ingestion.Infrastructure.Time;

namespace RetailMedia.Ingestion.Infrastructure;

/// <summary>Registers the adapters that implement the Application ports.</summary>
public static class DependencyInjection
{
    /// <summary>
    /// Wires ports to adapters. The publisher adapter is chosen by <c>Kafka:Provider</c>
    /// (<c>Kafka</c> or <c>InMemory</c>) so the service runs locally without a broker.
    /// </summary>
    public static IServiceCollection AddIngestionInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<KafkaOptions>().BindConfiguration(KafkaOptions.SectionName);
        services.AddOptions<SpoolOptions>().BindConfiguration(SpoolOptions.SectionName);
        services.AddOptions<TenantDirectoryOptions>().BindConfiguration(TenantDirectoryOptions.SectionName);

        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IClock, SystemClock>();
        services.AddSingleton<ITenantDirectory, ConfigurationTenantDirectory>();

        var provider = configuration.GetSection(KafkaOptions.SectionName).GetValue<PublisherProvider?>(nameof(KafkaOptions.Provider))
                       ?? PublisherProvider.InMemory;
        if (provider == PublisherProvider.Kafka)
        {
            services.AddSingleton<IEventPublisher, KafkaEventPublisher>();
        }
        else
        {
            services.AddSingleton<InMemoryEventPublisher>();
            services.AddSingleton<IEventPublisher>(sp => sp.GetRequiredService<InMemoryEventPublisher>());
        }

        services.AddSingleton<FileEventSpool>();
        services.AddSingleton<IEventSpool>(sp => sp.GetRequiredService<FileEventSpool>());
        services.AddHostedService<SpoolReplayService>();

        services.AddHealthChecks().AddCheck<SpoolHealthCheck>("spool", tags: ["ready"]);
        return services;
    }
}
