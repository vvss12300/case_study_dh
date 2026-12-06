using System.Globalization;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using RetailMedia.Insights.Application.Abstractions;
using RetailMedia.Insights.Domain.Common;
using RetailMedia.Insights.Domain.Querying;
using RetailMedia.Insights.Infrastructure.Persistence;

namespace RetailMedia.Insights.Infrastructure.Databricks;

/// <summary>Bound from the <c>Databricks</c> configuration section.</summary>
public sealed partial class DatabricksSqlOptions
{
    public const string SectionName = "Databricks";

    /// <summary>Workspace URL, e.g. <c>https://dbc-1234.cloud.databricks.com</c>.</summary>
    public string Host { get; set; } = "";

    /// <summary>Serverless SQL warehouse id (low idle cost).</summary>
    public string WarehouseId { get; set; } = "";

    /// <summary>OAuth M2M access token for the service principal (from Secrets Manager; never in source control).</summary>
    public string Token { get; set; } = "";

    /// <summary>Unity Catalog catalog and schema holding the gold tables, e.g. <c>retail_media.gold</c>.</summary>
    public string GoldSchema { get; set; } = "retail_media.gold";

    /// <summary>Guards against SQL injection through configuration: identifiers only.</summary>
    public bool IsValidSchema() => SchemaPattern().IsMatch(GoldSchema);

    [GeneratedRegex("^[A-Za-z0-9_]+\\.[A-Za-z0-9_]+$")]
    private static partial Regex SchemaPattern();
}

/// <summary>
/// Archive adapter: exact counts for ranges older than 13 months, from Delta gold through the
/// Databricks SQL warehouse (Statement Execution API).
/// </summary>
/// <remarks>
/// <para>Gold keeps, for 25 months:</para>
/// <list type="bullet">
/// <item><c>campaign_customer_day</c> - one row per (tenant, campaign, metric, day, customer_key). Distinct over a range is exact.</item>
/// <item><c>campaign_day_totals</c> - event totals per (tenant, campaign, metric, day).</item>
/// </list>
/// <para>Unity Catalog row filters restrict the service principal to the tenant in the query - the
/// warehouse-side equivalent of Lakebase RLS. All values are passed as named statement parameters.</para>
/// </remarks>
public sealed class DatabricksSqlArchiveStore(HttpClient http, DatabricksSqlOptions options) : IArchiveStore
{
    public async Task<ArchiveResult> CountExactAsync(TenantId tenant, Metric metric, CampaignId campaign, PlanSegment segment, Granularity granularity, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(segment);
        if (!options.IsValidSchema())
        {
            throw new InvalidOperationException("Databricks:GoldSchema must be 'catalog.schema'.");
        }

        var parameters = new[]
        {
            new StatementParameter("tenant", tenant.Value, "STRING"),
            new StatementParameter("campaign", campaign.Value, "STRING"),
            new StatementParameter("metric", metric.ToStorageName(), "STRING"),
            new StatementParameter("from_day", segment.FromDay!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "DATE"),
            new StatementParameter("to_day", segment.ToDay!.Value.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), "DATE"),
        };

        var where = "tenant_id = :tenant AND campaign_id = :campaign AND metric = :metric AND day BETWEEN :from_day AND :to_day";
        var totalSql = $"""
            SELECT
              (SELECT COUNT(DISTINCT customer_key) FROM {options.GoldSchema}.campaign_customer_day WHERE {where}) AS uniques,
              (SELECT COALESCE(SUM(events), 0)    FROM {options.GoldSchema}.campaign_day_totals   WHERE {where}) AS events
            """;

        var total = await ExecuteAsync(totalSql, parameters, cancellationToken);
        var uniques = long.Parse(total[0][0], CultureInfo.InvariantCulture);
        var events = long.Parse(total[0][1], CultureInfo.InvariantCulture);

        IReadOnlyList<SeriesPoint>? series = null;
        if (granularity == Granularity.Day)
        {
            var seriesSql = $"""
                SELECT c.day_start_utc, COUNT(DISTINCT c.customer_key), MAX(t.events)
                FROM {options.GoldSchema}.campaign_customer_day c
                JOIN {options.GoldSchema}.campaign_day_totals t USING (tenant_id, campaign_id, metric, day)
                WHERE c.{where.Replace(" AND ", " AND c.", StringComparison.Ordinal)}
                GROUP BY c.day_start_utc ORDER BY c.day_start_utc
                """;
            var rows = await ExecuteAsync(seriesSql, parameters, cancellationToken);
            series = rows.Select(r => new SeriesPoint(
                DateTimeOffset.Parse(r[0], CultureInfo.InvariantCulture),
                long.Parse(r[1], CultureInfo.InvariantCulture),
                long.Parse(r[2], CultureInfo.InvariantCulture))).ToList();
        }

        return new ArchiveResult(uniques, events, series);
    }

    private async Task<IReadOnlyList<string[]>> ExecuteAsync(string sql, StatementParameter[] parameters, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(new Uri(options.Host), "/api/2.0/sql/statements"))
        {
            Content = JsonContent.Create(new StatementRequest(options.WarehouseId, sql, parameters, "10s", "CANCEL", "INLINE", "JSON_ARRAY")),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Token);

        using var response = await http.SendAsync(request, cancellationToken);
        response.EnsureSuccessStatusCode();
        var body = await response.Content.ReadFromJsonAsync<StatementResponse>(cancellationToken)
                   ?? throw new HttpRequestException("Empty response from the SQL warehouse.");

        if (body.Status?.State != "SUCCEEDED")
        {
            // PENDING after the wait timeout (cancelled) or FAILED: surface as transient so the caller can fall back.
            throw new HttpRequestException($"SQL warehouse statement {body.Status?.State}: {body.Status?.Error?.Message}");
        }

        return body.Result?.DataArray ?? [];
    }

    private sealed record StatementParameter(
        [property: JsonPropertyName("name")] string Name,
        [property: JsonPropertyName("value")] string Value,
        [property: JsonPropertyName("type")] string Type);

    private sealed record StatementRequest(
        [property: JsonPropertyName("warehouse_id")] string WarehouseId,
        [property: JsonPropertyName("statement")] string Statement,
        [property: JsonPropertyName("parameters")] StatementParameter[] Parameters,
        [property: JsonPropertyName("wait_timeout")] string WaitTimeout,
        [property: JsonPropertyName("on_wait_timeout")] string OnWaitTimeout,
        [property: JsonPropertyName("disposition")] string Disposition,
        [property: JsonPropertyName("format")] string Format);

    private sealed record StatementResponse(
        [property: JsonPropertyName("status")] StatementStatus? Status,
        [property: JsonPropertyName("result")] StatementResult? Result);

    private sealed record StatementStatus(
        [property: JsonPropertyName("state")] string? State,
        [property: JsonPropertyName("error")] StatementError? Error);

    private sealed record StatementError([property: JsonPropertyName("message")] string? Message);

    private sealed record StatementResult([property: JsonPropertyName("data_array")] List<string[]>? DataArray);
}
