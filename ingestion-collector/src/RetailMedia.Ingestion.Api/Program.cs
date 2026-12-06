// -----------------------------------------------------------------------------
// Collector (Ingestion API) - composition root.
//
// This is the only place that knows about every layer. It wires:
//   Api (HTTP)  ->  Application (use cases, ports)  <-  Infrastructure (adapters)
// and configures cross-cutting concerns (logging, tracing, health, limits).
// -----------------------------------------------------------------------------
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using RetailMedia.Ingestion.Api.Endpoints;
using RetailMedia.Ingestion.Api.Observability;
using RetailMedia.Ingestion.Application;
using RetailMedia.Ingestion.Infrastructure;
using RetailMedia.Ingestion.Infrastructure.Kafka;

var builder = WebApplication.CreateBuilder(args);

builder.AddObservability();

// Hard cap on body size, before any of our code runs (the WAF enforces the same limit at the edge).
builder.WebHost.ConfigureKestrel(k =>
    k.Limits.MaxRequestBodySize = builder.Configuration.GetValue("Ingestion:MaxBodyBytes", 1024 * 1024));

builder.Services
    .AddIngestionApplication()
    .AddIngestionInfrastructure(builder.Configuration)
    .AddPerTenantRateLimiting(builder.Configuration)
    .AddSdkCors()
    .AddProblemDetails()
    .AddOpenApi();

// Behind CloudFront + ALB the client IP arrives in X-Forwarded-For. In production, restrict
// KnownProxies/KnownNetworks to the VPC CIDR so a client cannot spoof its own IP.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    o.KnownIPNetworks.Clear();
    o.KnownProxies.Clear();
});

var app = builder.Build();

app.UseForwardedHeaders();
app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseCors();
app.UseRateLimiter();

app.MapCollectEndpoints();

// Liveness: the process is up. Readiness: the pod should receive traffic (spool not backed up).
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi(); // GET /openapi/v1.json

    // Development only: inspect what would have been written to Kafka / the DLQ.
    app.MapGet("/debug/published", (IServiceProvider sp) =>
        sp.GetService<InMemoryEventPublisher>() is { } mem
            ? Results.Ok(new { published = mem.Published.TakeLast(50), rejected = mem.Rejected.TakeLast(50) })
            : Results.NotFound("Only available with Kafka:Provider=InMemory"));
}

app.Run();

/// <summary>Exposed for <c>WebApplicationFactory</c> in the integration tests.</summary>
public partial class Program;
