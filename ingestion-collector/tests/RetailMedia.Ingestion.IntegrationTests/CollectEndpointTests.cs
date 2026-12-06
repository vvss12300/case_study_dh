using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using RetailMedia.Ingestion.Api.Endpoints;
using RetailMedia.Ingestion.Application.Authentication;
using RetailMedia.Ingestion.Infrastructure.Kafka;

namespace RetailMedia.Ingestion.IntegrationTests;

/// <summary>
/// Runs the real HTTP pipeline in memory (routing, auth, rate limiting, JSON, use case) with the
/// in-memory publisher instead of Kafka. Tenants come from appsettings.Development.json.
/// </summary>
public sealed class CollectEndpointTests : IClassFixture<CollectEndpointTests.Factory>
{
    private const string AcmeKey = "wk_acme_demo_123";
    private const string AcmeOrigin = "https://shop.acme.example";
    private readonly Factory _factory;

    public CollectEndpointTests(Factory factory) => _factory = factory;

    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("Spool:Directory", Path.Combine(Path.GetTempPath(), "collector-it-" + Guid.NewGuid().ToString("N")));
        }
    }

    private static string Batch(params string[] events) => $$"""{"events":[{{string.Join(",", events)}}]}""";

    private static string Click(string? id = null) => $$"""
        {"eventId":"{{id ?? Guid.NewGuid().ToString()}}","type":"ad_click","occurredAt":"{{DateTimeOffset.UtcNow:O}}",
         "userId":"user-1","campaignId":"8812331","clickId":"c1","consent":true}
        """;

    private HttpRequestMessage Request(string body, string? key = AcmeKey, string? origin = AcmeOrigin)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, "/v1/events") { Content = new StringContent(body, Encoding.UTF8, "application/json") };
        if (key is not null) request.Headers.Add(CollectEndpoints.WriteKeyHeader, key);
        if (origin is not null) request.Headers.Add("Origin", origin);
        return request;
    }

    [Fact]
    public async Task Valid_batch_returns_200_after_publish()
    {
        var client = _factory.CreateClient();
        var response = await client.SendAsync(Request(Batch(Click(), Click())));

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<IngestResponse>();
        Assert.Equal(2, body!.Accepted);
        Assert.Empty(body.Rejected);
    }

    [Fact]
    public async Task Invalid_events_are_listed_but_do_not_fail_the_batch()
    {
        var client = _factory.CreateClient();
        var response = await client.SendAsync(Request(Batch(Click(), """{"eventId":"x","type":"ad_click"}""")));

        var body = await response.Content.ReadFromJsonAsync<IngestResponse>();
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, body!.Accepted);
        Assert.Equal("InvalidSchema", Assert.Single(body.Rejected).Reason);
    }

    [Theory]
    [InlineData("wk_unknown", AcmeOrigin)]
    [InlineData(AcmeKey, "https://evil.example")]
    [InlineData(null, AcmeOrigin)]
    public async Task Bad_credentials_return_401(string? key, string? origin)
    {
        var response = await _factory.CreateClient().SendAsync(Request(Batch(Click()), key, origin));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task Malformed_json_returns_400()
    {
        var response = await _factory.CreateClient().SendAsync(Request("{not json"));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Signed_server_request_may_send_orders()
    {
        var body = Batch($$"""{"eventId":"{{Guid.NewGuid()}}","type":"order","occurredAt":"{{DateTimeOffset.UtcNow:O}}","userId":"u1","orderId":"o-9","consent":true}""");
        var ts = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(CultureInfo.InvariantCulture);
        var secret = Convert.FromBase64String("YWNtZS1kZW1vLXNpZ25pbmctc2VjcmV0LWRldi1vbmx5");
        var signature = "sha256=" + Convert.ToHexStringLower(SourceAuthenticator.ComputeSignature(secret, ts, Encoding.UTF8.GetBytes(body)));

        var request = Request(body, origin: null);
        request.Headers.Add(CollectEndpoints.SignatureHeader, signature);
        request.Headers.Add(CollectEndpoints.TimestampHeader, ts);

        var response = await _factory.CreateClient().SendAsync(request);
        var result = await response.Content.ReadFromJsonAsync<IngestResponse>();

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, result!.Accepted);
    }

    [Fact]
    public async Task Broker_outage_returns_503_with_retry_after()
    {
        var publisher = _factory.Services.GetRequiredService<InMemoryEventPublisher>();
        publisher.SimulateUnavailableOverride = true;
        try
        {
            var response = await _factory.CreateClient().SendAsync(Request(Batch(Click())));

            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.NotNull(response.Headers.RetryAfter);
        }
        finally
        {
            publisher.SimulateUnavailableOverride = null;
        }
    }

    [Fact]
    public async Task Liveness_endpoint_is_up()
    {
        var response = await _factory.CreateClient().GetAsync("/health/live");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }
}
