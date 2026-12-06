using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using RetailMedia.Insights.Api.Auth;
using RetailMedia.Insights.Application.Insights;
using RetailMedia.Insights.Domain.Common;

namespace RetailMedia.Insights.Api.Controllers;

/// <summary>
/// Campaign insights: unique customers who saw, clicked, or clicked-then-added-to-basket.
/// </summary>
/// <remarks>
/// <para>One action serves all three endpoints from the case study, because the three metrics share the
/// same tables, plan and merge logic - only the <c>metric</c> differs:</para>
/// <code>
/// GET /v1/ad/{campaignId}/clicks
/// GET /v1/ad/{campaignId}/impressions
/// GET /v1/ad/{campaignId}/clickToBasket
/// </code>
/// <para>The controller is deliberately thin (routing, binding, validation, HTTP mapping). The tenant is
/// read from the validated JWT - never from the URL or query - and everything else is in
/// <see cref="IInsightService"/>.</para>
/// </remarks>
[ApiController]
[Route("v1/ad/{campaignId}")]
[Authorize(Policy = AuthSetup.ReaderPolicy)]
[Produces("application/json")]
public sealed class InsightsController(IInsightService svc) : ControllerBase
{
    /// <summary>Unique customers for a campaign and metric over a date range.</summary>
    /// <param name="campaignId">Campaign id, e.g. <c>8812331</c>.</param>
    /// <param name="metric"><c>clicks</c>, <c>impressions</c> or <c>clickToBasket</c>.</param>
    /// <param name="q">Range (<c>from</c>, <c>to</c>), <c>granularity</c>, <c>mode</c>, <c>tz</c>.</param>
    /// <param name="ct">Request cancellation.</param>
    /// <response code="200">The answer, labelled provisional, final, mixed or stale.</response>
    /// <response code="400">Invalid parameters or a range the platform cannot answer (see <c>code</c>).</response>
    /// <response code="401">Missing or invalid token.</response>
    /// <response code="404">No such campaign <b>for this tenant</b> (another tenant's campaign also returns 404).</response>
    /// <response code="503">Stores unavailable and no cached answer to fall back on.</response>
    [HttpGet("{metric:regex(^(clicks|impressions|clickToBasket)$)}")]
    [ProducesResponseType<InsightResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status404NotFound)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<InsightResponse>> Get(
        string campaignId, Metric metric, [FromQuery] InsightQuery q, CancellationToken ct)
    {
        if (!CampaignId.TryCreate(campaignId, out var campaign))
        {
            return NotFound();
        }

        var tenant = User.TenantId(); // from JWT claims
        var res = await svc.UniqueCustomersAsync(tenant, metric, campaign, q, ct);
        return res is null ? NotFound() : Ok(res);
    }
}
