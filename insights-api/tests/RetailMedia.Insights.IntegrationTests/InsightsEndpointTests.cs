using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;

namespace RetailMedia.Insights.IntegrationTests;

/// <summary>
/// End-to-end through the real pipeline (JWT validation, authorisation policy, routing, model binding,
/// service, planner, demo store, problem details). Uses the Development configuration: in-memory demo
/// data and locally signed tokens from <c>POST /dev/token</c>.
/// </summary>
public sealed class InsightsEndpointTests(InsightsEndpointTests.Factory factory) : IClassFixture<InsightsEndpointTests.Factory>
{
    public sealed class Factory : WebApplicationFactory<Program>
    {
        protected override void ConfigureWebHost(IWebHostBuilder builder) => builder.UseEnvironment("Development");
    }

    private static readonly string Today = DateTime.UtcNow.ToString("yyyy-MM-dd");
    private static readonly string TwoWeeksAgo = DateTime.UtcNow.AddDays(-14).ToString("yyyy-MM-dd");

    private async Task<HttpClient> ClientFor(string tenant)
    {
        var client = factory.CreateClient();
        var response = await client.PostAsJsonAsync("/dev/token", new { tenantId = tenant });
        response.EnsureSuccessStatusCode();
        var token = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("access_token").GetString();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    [Fact]
    public async Task Requests_without_a_token_are_rejected()
    {
        var response = await factory.CreateClient().GetAsync($"/v1/ad/8812331/clicks?from={TwoWeeksAgo}&to={Today}");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("clicks")]
    [InlineData("impressions")]
    [InlineData("clickToBasket")]
    public async Task All_three_metrics_answer_with_the_documented_shape(string metric)
    {
        var client = await ClientFor("acme");

        var response = await client.GetAsync($"/v1/ad/8812331/{metric}?from={TwoWeeksAgo}&to={Today}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("8812331", body.GetProperty("campaignId").GetString());
        Assert.Equal(metric, body.GetProperty("metric").GetString());
        Assert.True(body.GetProperty("uniqueCustomers").GetInt64() > 0);
        Assert.True(body.GetProperty("totalEvents").GetInt64() >= body.GetProperty("uniqueCustomers").GetInt64());
        Assert.Equal("mixed", body.GetProperty("status").GetString());
        Assert.Equal("hll, within 1%", body.GetProperty("accuracy").GetString());
    }

    [Fact]
    public async Task Tenant_A_cannot_read_tenant_B_campaign_and_cannot_tell_it_exists()
    {
        var globex = await ClientFor("globex");

        var otherTenants = await globex.GetAsync($"/v1/ad/8812331/clicks?from={TwoWeeksAgo}&to={Today}");
        var missing = await globex.GetAsync($"/v1/ad/does-not-exist/clicks?from={TwoWeeksAgo}&to={Today}");

        Assert.Equal(HttpStatusCode.NotFound, otherTenants.StatusCode);
        Assert.Equal(missing.StatusCode, otherTenants.StatusCode); // indistinguishable
    }

    [Fact]
    public async Task Final_mode_returns_exact_final_numbers()
    {
        var client = await ClientFor("acme");
        var response = await client.GetAsync($"/v1/ad/8812331/clicks?from={TwoWeeksAgo}&to={Today}&mode=final");

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("final", body.GetProperty("status").GetString());
        Assert.Equal("exact", body.GetProperty("accuracy").GetString());
    }

    [Fact]
    public async Task Day_granularity_returns_a_series()
    {
        var client = await ClientFor("acme");
        var response = await client.GetAsync($"/v1/ad/8812331/impressions?from={TwoWeeksAgo}&to={Today}&granularity=day");

        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(15, body.GetProperty("series").GetArrayLength());
    }

    [Fact]
    public async Task Invalid_range_returns_problem_details_with_a_code()
    {
        var client = await ClientFor("acme");
        var response = await client.GetAsync($"/v1/ad/8812331/clicks?from={Today}&to={TwoWeeksAgo}");

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("INVALID_RANGE", body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Missing_dates_fail_model_validation()
    {
        var client = await ClientFor("acme");
        var response = await client.GetAsync("/v1/ad/8812331/clicks");
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Unknown_metric_is_not_routed()
    {
        var client = await ClientFor("acme");
        var response = await client.GetAsync($"/v1/ad/8812331/conversions?from={TwoWeeksAgo}&to={Today}");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }
}
