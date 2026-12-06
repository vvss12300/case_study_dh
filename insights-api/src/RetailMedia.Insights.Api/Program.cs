// -----------------------------------------------------------------------------
// Insights API - composition root.
//
// The only place that knows every layer:
//   Api (controllers, auth, HTTP errors)
//     -> Application (InsightService, ports)
//       -> Domain (planner, sketches, aggregation)
//   Infrastructure (Lakebase, SQL warehouse, Redis, demo store) implements the ports.
// -----------------------------------------------------------------------------
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using RetailMedia.Insights.Api.Auth;
using RetailMedia.Insights.Api.ErrorHandling;
using RetailMedia.Insights.Api.Observability;
using RetailMedia.Insights.Application;
using RetailMedia.Insights.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

builder.AddObservability();

builder.Services
    .AddInsightsApplication()
    .AddInsightsInfrastructure(builder.Configuration)
    .AddInsightsAuth(builder.Configuration);

builder.Services
    .AddControllers()
    .AddJsonOptions(o =>
    {
        // "status": "mixed", "metric": "clickToBasket", "granularity": "day" - as in the design document.
        o.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.CamelCase));
        o.JsonSerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    });

builder.Services.AddProblemDetails();
builder.Services.AddExceptionHandler<InsightsExceptionHandler>();
builder.Services.AddOpenApi();
builder.Services.AddHealthChecks();

var app = builder.Build();

app.UseExceptionHandler();
app.UseStatusCodePages();
app.UseAuthentication();
app.UseAuthorization();

app.MapControllers();
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") });

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi(); // GET /openapi/v1.json
    if (app.Services.GetRequiredService<AuthOptions>().EnableDevTokenEndpoint)
    {
        app.MapDevTokenEndpoint();
    }
}

app.Run();

/// <summary>Exposed for <c>WebApplicationFactory</c> in the integration tests.</summary>
public partial class Program;
