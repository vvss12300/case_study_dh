using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;
using RetailMedia.Insights.Application.Abstractions;
using RetailMedia.Insights.Domain.Querying;

namespace RetailMedia.Insights.Api.ErrorHandling;

/// <summary>
/// Maps exceptions from the inner layers to RFC 9457 problem details, so the domain and use cases never
/// reference HTTP. Unknown exceptions fall through to the default 500 handler (no stack traces leak).
/// </summary>
public sealed class InsightsExceptionHandler(IProblemDetailsService problemDetails) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(httpContext);
        ProblemDetails? problem = exception switch
        {
            InvalidQueryException iq => new ProblemDetails
            {
                Status = StatusCodes.Status400BadRequest,
                Title = "The query cannot be answered as asked.",
                Detail = iq.Message,
                Extensions = { ["code"] = iq.Code },
            },
            DataSourceUnavailableException => new ProblemDetails
            {
                Status = StatusCodes.Status503ServiceUnavailable,
                Title = "Insight stores are temporarily unavailable.",
                Detail = "No cached answer is available. Retry shortly.",
            },
            KeyNotFoundException => new ProblemDetails
            {
                Status = StatusCodes.Status403Forbidden,
                Title = "The tenant in the token is not configured.",
            },
            _ => null,
        };

        if (problem is null)
        {
            return false;
        }

        if (problem.Status == StatusCodes.Status503ServiceUnavailable)
        {
            httpContext.Response.Headers.RetryAfter = "1";
        }

        httpContext.Response.StatusCode = problem.Status!.Value;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
            Exception = exception,
        });
    }
}
