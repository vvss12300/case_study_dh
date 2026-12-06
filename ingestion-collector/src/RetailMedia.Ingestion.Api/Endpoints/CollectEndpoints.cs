using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Options;
using RetailMedia.Ingestion.Application;
using RetailMedia.Ingestion.Application.Authentication;
using RetailMedia.Ingestion.Application.Contracts;
using RetailMedia.Ingestion.Application.Ingestion;

namespace RetailMedia.Ingestion.Api.Endpoints;

/// <summary>One rejected event in the response. The SDK must drop these, not retry them.</summary>
/// <param name="Index">Position in the submitted batch.</param>
/// <param name="EventId">Event id as submitted.</param>
/// <param name="Reason">Machine readable reason, e.g. <c>MissingRequiredField</c>.</param>
/// <param name="Detail">Short detail, e.g. <c>campaignId</c>.</param>
public sealed record RejectedEventResponse(int Index, string? EventId, string Reason, string? Detail);

/// <summary>Response body of <c>POST /v1/events</c>.</summary>
/// <param name="Accepted">Number of events durably acknowledged by Kafka.</param>
/// <param name="Rejected">Events rejected by validation.</param>
public sealed record IngestResponse(int Accepted, IReadOnlyList<RejectedEventResponse> Rejected);

/// <summary>Source-generated JSON metadata for the HTTP contract (no reflection on the hot path).</summary>
[JsonSourceGenerationOptions(JsonSerializerDefaults.Web)]
[JsonSerializable(typeof(IncomingBatch))]
[JsonSerializable(typeof(IngestResponse))]
public sealed partial class ApiJsonContext : JsonSerializerContext;

/// <summary>
/// HTTP endpoints of the collector.
/// </summary>
/// <remarks>
/// <para>
/// Minimal APIs are used here rather than MVC controllers: this is the busiest path in the platform
/// (p99 acknowledgement target 50 ms), it has a single endpoint, and minimal APIs avoid the MVC filter
/// pipeline and model binding overhead. The endpoint is a thin adapter: it translates HTTP into a
/// use-case command and the result back into HTTP. All rules live in the Application layer.
/// </para>
/// <para>Status codes:</para>
/// <list type="table">
/// <item><term>200</term><description>Valid events are in Kafka. <c>rejected</c> lists events the SDK must drop.</description></item>
/// <item><term>400</term><description>Body is not valid JSON or has no events.</description></item>
/// <item><term>401</term><description>Unknown write key, origin not allowed, or bad signature (same message for all).</description></item>
/// <item><term>413</term><description>Body or batch too large.</description></item>
/// <item><term>429</term><description>Per-tenant rate limit exceeded.</description></item>
/// <item><term>503</term><description>Kafka did not acknowledge; retry after <c>Retry-After</c> seconds with the same event ids.</description></item>
/// </list>
/// </remarks>
public static partial class CollectEndpoints
{
    /// <summary>Header carrying the tenant's write key.</summary>
    public const string WriteKeyHeader = "X-Write-Key";

    /// <summary>Header carrying the HMAC signature for server sources: <c>sha256=&lt;hex&gt;</c>.</summary>
    public const string SignatureHeader = "X-Signature";

    /// <summary>Header carrying the Unix timestamp (seconds) included in the signature.</summary>
    public const string TimestampHeader = "X-Timestamp";

    /// <summary>Maps the collector endpoints.</summary>
    public static IEndpointRouteBuilder MapCollectEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/v1/events", CollectAsync)
            .WithName("CollectEvents")
            .WithSummary("Accept a batch of shopper and ad events.")
            .WithDescription("Validates, pseudonymises and writes events to Kafka. Responds 200 only after Kafka acknowledged them.")
            .Accepts<IncomingBatch>("application/json")
            .Produces<IngestResponse>(StatusCodes.Status200OK)
            .Produces<IngestResponse>(StatusCodes.Status503ServiceUnavailable)
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status401Unauthorized)
            .ProducesProblem(StatusCodes.Status413PayloadTooLarge)
            .RequireRateLimiting(RateLimiting.PerTenantPolicy)
            .RequireCors(Cors.SdkPolicy);

        return app;
    }

    private static async Task<IResult> CollectAsync(
        HttpContext http,
        SourceAuthenticator authenticator,
        IngestEventBatchHandler handler,
        IOptions<IngestionOptions> options,
        ILoggerFactory loggerFactory,
        CancellationToken cancellationToken)
    {
        var logger = loggerFactory.CreateLogger("Collect");
        var limits = options.Value;

        // 1. Read the raw body once: the HMAC must be checked over the exact bytes received.
        //    Kestrel's MaxRequestBodySize already rejects oversize bodies with 413.
        using var buffer = new MemoryStream();
        await http.Request.Body.CopyToAsync(buffer, cancellationToken);
        var body = buffer.GetBuffer().AsMemory(0, (int)buffer.Length);

        // 2. Authenticate: the tenant comes from the credentials, never from the payload.
        var headers = http.Request.Headers;
        var auth = await authenticator.AuthenticateAsync(
            new SourceCredentials(headers[WriteKeyHeader], headers.Origin, headers[SignatureHeader], headers[TimestampHeader], body),
            cancellationToken);

        if (!auth.Succeeded)
        {
            LogAuthFailed(logger, auth.Failure);
            return Results.Problem(statusCode: StatusCodes.Status401Unauthorized, title: "Invalid credentials");
        }

        var tenant = auth.Tenant!;
        using var scope = logger.BeginScope(new KeyValuePair<string, object>[] { new("tenant_id", tenant.TenantId.Value) });

        // 3. Parse. A malformed body fails the batch; malformed events inside a valid body do not.
        IncomingBatch? batch;
        try
        {
            batch = JsonSerializer.Deserialize(body.Span, ApiJsonContext.Default.IncomingBatch);
        }
        catch (JsonException ex)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Malformed JSON", detail: ex.Message);
        }

        if (batch?.Events is not { Count: > 0 } events)
        {
            return Results.Problem(statusCode: StatusCodes.Status400BadRequest, title: "Batch contains no events");
        }

        if (events.Count > limits.MaxEventsPerBatch)
        {
            return Results.Problem(statusCode: StatusCodes.Status413PayloadTooLarge, title: $"At most {limits.MaxEventsPerBatch} events per batch");
        }

        // 4. Run the use case.
        var result = await handler.HandleAsync(
            new IngestEventBatchCommand(tenant, auth.Signed, events, http.Connection.RemoteIpAddress?.ToString(), headers.UserAgent),
            cancellationToken);

        var response = new IngestResponse(
            result.AcceptedCount,
            result.Rejected.Select(r => new RejectedEventResponse(r.Index, r.EventId, r.Reason.ToString(), r.Detail)).ToList());

        if (result.Status == IngestStatus.Unavailable)
        {
            http.Response.Headers.RetryAfter = limits.RetryAfterSeconds.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(response, ApiJsonContext.Default.IngestResponse, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        return Results.Json(response, ApiJsonContext.Default.IngestResponse);
    }

    [LoggerMessage(EventId = 2001, Level = LogLevel.Warning, Message = "Rejected ingest request: {Reason}")]
    private static partial void LogAuthFailed(ILogger logger, string? reason);
}
