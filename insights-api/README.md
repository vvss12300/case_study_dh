# Insights API

The **Serve** stage of the real-time retail media insights platform.

The API answers the three questions in the case study for any campaign, over any range up to 25 months:

```
GET /v1/ad/{campaignId}/clicks          -> customers who clicked the ad
GET /v1/ad/{campaignId}/impressions     -> customers who saw the ad
GET /v1/ad/{campaignId}/clickToBasket   -> customers who added a promoted product to the basket after clicking
```

It handles **real-time and historical queries through one endpoint**. A pure *query planner* splits the requested range into pre-aggregated tiers:

- live minute and hour roll-ups;
- reconciled daily rows;
- the Delta archive.

The API merges the customer **sketches** from those tiers and labels every answer `provisional`, `final`, `mixed` or `stale`.

> Targets from the design: **p99 < 150 ms** for live ranges, **p99 < 800 ms** for 25-month history, **99.9%** availability, live numbers **within 1%**, exact at **T+1**.

---

## Contents

1. [Quick start](#1-quick-start)
2. [API reference](#2-api-reference)
3. [How a request is answered](#3-how-a-request-is-answered)
4. [Architecture](#4-architecture)
5. [Key design decisions](#5-key-design-decisions)
6. [Multi-tenancy and security](#6-multi-tenancy-and-security)
7. [Performance and reliability](#7-performance-and-reliability)
8. [Data model (Lakebase)](#8-data-model-lakebase)
9. [Configuration](#9-configuration)
10. [Observability](#10-observability)
11. [Testing](#11-testing)
12. [Build and deployment](#12-build-and-deployment)
13. [Production hardening and next steps](#13-production-hardening-and-next-steps)

---

## 1. Quick start

**Prerequisites:** the .NET 10 SDK. In `Development` the API uses a **deterministic in-memory demo store**, so you don't need Lakebase, Databricks or Redis. It also issues local JWTs.

```powershell
dotnet run --project src/RetailMedia.Insights.Api        # http://localhost:5090
```

```powershell
# 1. Get a development token for demo tenant "acme"
$token = (Invoke-RestMethod -Method Post http://localhost:5090/dev/token -ContentType application/json -Body '{"tenantId":"acme"}').access_token
$h = @{ Authorization = "Bearer $token" }

# 2. The worked example from the design document (crosses F -> "mixed")
Invoke-RestMethod "http://localhost:5090/v1/ad/8812331/clicks?from=2026-11-01&to=2026-12-05" -Headers $h
```

```json
{
  "campaignId": "8812331",
  "metric": "clicks",
  "from": "2026-11-01",
  "to": "2026-12-05",
  "timeZone": "Europe/London",
  "granularity": "total",
  "uniqueCustomers": 25918,
  "totalEvents": 40196,
  "status": "mixed",
  "freshnessSeconds": 2,
  "accuracy": "hll, within 1%",
  "generatedAt": "2026-12-05T14:30:00.49+00:00"
}
```

**Demo data:**

| Tenant | Time zone | Campaigns |
|---|---|---|
| `acme` | Europe/London | `8812331`, `8812332` |
| `globex` | Asia/Kolkata (UTC+5:30, exercises half-hour day boundaries) | `7700001` |

More calls are in [`requests.http`](requests.http): final mode, live mode, daily series, the archive tier, cross-tenant 404 and validation errors. To run the tests:

```powershell
dotnet test
```

---

## 2. API reference

### `GET /v1/ad/{campaignId}/{metric}`

`metric` is one of `clicks`, `impressions` or `clickToBasket`. All three share the same code path.

**Authentication:** `Authorization: Bearer <JWT>`. The token must carry a `tenant_id` claim and the `insights:read` scope. **The tenant always comes from the token.**

| Query parameter | Values | Default | Notes |
|---|---|---|---|
| `from` | ISO date | **required** | First day, inclusive. |
| `to` | ISO date | **required** | Last day, inclusive. If it's in the future, the range is cut at *now*. At most **25 months** back. |
| `granularity` | `total`, `hour`, `day` | `total` | `hour` is only available for the last 35 days. At most 1,000 points. |
| `mode` | `auto`, `live`, `final` | `auto` | See below. |
| `tz` | IANA id, e.g. `America/New_York` | retailer's zone | A non-retailer zone is answered from hour rows (last 35 days). |

| `mode` | Meaning | Typical use |
|---|---|---|
| `auto` | Final numbers for reconciled days, live numbers after that. | Dashboards |
| `live` | Only the provisional part after the last final day **F**. | Ad pacing |
| `final` | Only reconciled days; the range is cut at F. | Billing, reports |

### Response

| Field | Description |
|---|---|
| `uniqueCustomers` | **The answer.** Distinct customers across the whole range. Merged, never summed. |
| `totalEvents` | Event total (supports CPC billing). |
| `status` | `provisional` (live, can still change), `final` (reconciled, won't change), `mixed` (both) or `stale` (served from cache because the stores failed). |
| `freshnessSeconds` | Age of the newest live roll-up. Omitted for final-only answers. |
| `accuracy` | `exact` (bitmap union or SQL distinct) or `hll, within 1%`. |
| `series` | `[{ start, uniqueCustomers, totalEvents }]` when `granularity` is `hour` or `day`. |
| `timeZone`, `from`, `to`, `granularity`, `generatedAt` | Echo the request and say when the answer was computed. |

### Status codes

| Code | When |
|---|---|
| **200** | Answer, always labelled. |
| **400** | Model validation failed (missing or invalid dates, unknown enum), or the planner refused the range. The body is RFC 9457 problem details with a machine-readable `code`: `INVALID_RANGE`, `RANGE_TOO_OLD`, `NO_FINAL_DATA`, `NO_LIVE_DATA`, `ARCHIVE_AND_LIVE`, `HOURLY_TOO_OLD`, `TIMEZONE_NOT_SUPPORTED`, `INVALID_TIMEZONE` or `TOO_MANY_POINTS`. |
| **401** | Missing, expired or invalid token. |
| **403** | Token is valid but lacks the scope, or its tenant isn't configured. |
| **404** | The campaign doesn't exist **or belongs to another tenant**. The two cases are indistinguishable, so ids can't be probed. An unknown metric also gives 404, because the route doesn't match. |
| **503** | The stores are unavailable and no cached answer exists. Includes `Retry-After`. |

### Other endpoints

| Endpoint | Purpose |
|---|---|
| `POST /dev/token` `{ "tenantId": "acme" }` | **Development only.** Issues a 1-hour token for a demo tenant. |
| `GET /health/live`, `GET /health/ready` | Liveness. Readiness includes a Lakebase check when that provider is configured. |
| `GET /openapi/v1.json` | OpenAPI document (Development). |

---

## 3. How a request is answered

### The sequence (design document, page 6)

```mermaid
sequenceDiagram
    autonumber
    participant C as Client
    participant G as API Gateway
    participant A as InsightsController
    participant S as InsightService
    participant R as Redis
    participant P as QueryPlanner
    participant L as Lakebase
    participant W as SQL warehouse

    C->>G: GET /v1/ad/8812331/clicks?from=2026-11-01&to=2026-12-05 + JWT
    G->>A: JWT valid (validated again in-service); tenant_id claim
    A->>S: UniqueCustomersAsync(tenant, metric, campaign, query)
    S->>L: campaign owned by tenant? (else 404, not 403)
    S->>R: GET cache key
    R-->>S: miss
    Note over S: identical concurrent misses share one computation (SingleFlight)
    S->>P: Plan(range, mode, tz, F, now)
    P-->>S: Day[1 Nov - 4 Dec] + Hour[5 Dec 00-14h] + Minute[14:00-14:30], mixed, TTL 5 s
    par segments read in parallel
        S->>L: SELECT day rows (bitmap + hll)
        S->>L: SELECT hour rows (hll)
        S->>L: SELECT minute rows (hll)
    end
    opt range older than 13 months
        S->>W: exact COUNT(DISTINCT) over Delta gold
    end
    S->>S: merge sketches, set status and freshness
    S->>R: SET result (fresh 5 s, kept 15 min as stale fallback)
    S-->>C: 200 { uniqueCustomers, status, freshnessSeconds, accuracy }
```

### Which data answers which range (`QueryPlanner`)

F is the last day reconciled by the nightly job. It's ready by 09:00 in the retailer's time zone.

| Requested range | Read from | Unique customers counted by | Status | Cache TTL |
|---|---|---|---|---|
| Today only (after F) | minute + hour rows | merging HLL sketches (within 1%) | `provisional` | 5 s |
| Fully before F, within 13 months | day rows | union of exact bitmaps | `final` | 24 h |
| Crosses F | day + hour + minute rows | merging HLL sketches (day rows keep one too) | `mixed` | 5 s |
| Older than 13 months | Delta gold via SQL warehouse | exact `COUNT(DISTINCT)` | `final` | 24 h |

The live part after F is split so each slice uses the cheapest tier:

```
     F+1 local midnight                                now
 ... ─────┼──────────┬──────────────────────────┬───────┼
          │ minute   │ hour rows (whole UTC hrs) │minute │
          │ (partial │                           │(cur.  │
          │  hour)   │                           │ hour) │
```

- **Half-hour time zones.** In India (UTC+5:30), local midnight is 18:30 UTC, so the first 30 minutes come from minute rows.
- **Daylight saving.** Local midnights are converted with `TimeZoneInfo`, so a DST day is 23 or 25 hours long and the plan follows it exactly. Unit tests cover the UK spring change and the US autumn change.
- **Archive plus live.** The planner rejects this mix (`ARCHIVE_AND_LIVE`), because exact warehouse counts can't be merged with HLL sketches. Use `mode=final`, or end the range at F.

### Why sketches, not sums

Hour 1 saw customers {A, B}. Hour 2 saw {B, C}. Adding the hourly counts gives 2 + 2 = 4, but B is one customer, so the right answer is **3**. Merging the two sketches gives 3. `HyperLogLog.Merge` is a register-wise max, so it's idempotent: a replayed event can never inflate a count. Event totals (`totalEvents`) *are* sums, because each event lands in exactly one bucket.

---

## 4. Architecture

### Code structure (design document, page 7)

```mermaid
flowchart TB
    CT["<b>InsightsController</b><br/>routing, model binding, validation"] --> SV
    SV["<b>InsightService</b><br/>tenant check, cache, coalescing, orchestration, stale fallback"] --> PL
    SV --> RP
    PL["<b>QueryPlanner</b> (Domain)<br/>range → tiers; pure, unit tested"]
    SV --> AG["<b>InsightAggregator</b> (Domain)<br/>merge sketches, freshness, series"]
    RP["<b>IInsightRepository</b><br/>one interface for all stores"] --> RS
    RS["ResilientInsightRepository<br/>(decorator: timeout + retry)"] --> CO["CompositeInsightRepository<br/>(routes tiers)"]
    CO --> LB["LakebaseStore<br/>(Npgsql, RLS)"]
    CO --> DW["DatabricksSqlArchiveStore<br/>(Statement Execution API)"]
    CO --> DM["DemoDataStore<br/>(in-memory, Development)"]
    SV --> CA["IInsightCache"]
    CA --> RD["RedisInsightCache"]
    CA --> MC["MemoryInsightCache"]
```

Swapping a store means writing one new adapter. For example, moving the serving store from Lakebase to ClickHouse is a new `IRollupStore`; no Application or Domain code changes.

### Layers and folders

```
src/
├── RetailMedia.Insights.Domain/              # pure business logic, no I/O
│   ├── Common/      TenantId, CampaignId (value objects), Metric (+ storage names)
│   ├── Sketches/    HyperLogLog (Ertl estimator), CustomerBitmap (exact), Hash64
│   ├── Rollups/     RollupRow, DataTier
│   └── Querying/    QueryPlanner, QueryModel (plan, modes, status, retention), InsightAggregator
├── RetailMedia.Insights.Application/         # use case + ports
│   ├── Abstractions/ Ports.cs: IInsightRepository, IInsightCache, ICampaigns, ITenantSettingsProvider, IClock
│   ├── Insights/     InsightService, InsightQuery / InsightResponse, CacheKey, InsightsOptions, InsightsTelemetry
│   └── Common/       SingleFlight (request coalescing)
├── RetailMedia.Insights.Infrastructure/      # adapters
│   ├── Lakebase/     LakebaseStore (roll-ups, ownership, tenant settings; RLS per transaction)
│   ├── Databricks/   DatabricksSqlArchiveStore (exact counts from Delta gold)
│   ├── Caching/      RedisInsightCache, MemoryInsightCache
│   ├── Persistence/  CompositeInsightRepository, ResilientInsightRepository (Polly)
│   ├── InMemory/     DemoDataStore (deterministic demo data for all ports)
│   └── Time/         SystemClock
└── RetailMedia.Insights.Api/                 # HTTP host
    ├── Controllers/  InsightsController
    ├── Auth/         AuthSetup (JWT, policy, TenantId() claim helper, dev token endpoint)
    ├── ErrorHandling/InsightsExceptionHandler (exceptions → problem details)
    ├── Observability/ObservabilityExtensions
    └── Program.cs    composition root
db/
└── lakebase-schema.sql                       # tables, primary keys, partitions, RLS policies, read-only role
```

---

## 5. Key design decisions

| Decision | Why | Trade-off |
|---|---|---|
| **One action for three metrics** | They share tables, plan and merge logic; only the `metric` column differs. A new metric is one enum value plus one roll-up. | The route needs a regex constraint so unknown metrics give 404. |
| **Pure `QueryPlanner` in the Domain** | The trickiest rules live here: split at F, retention tiers, time zones, DST, labels. Purity makes them exhaustively testable. | The caller has to fetch F, the tenant zone and *now* first. |
| **Merge sketches in the API** | Lakebase stays a simple key-value-like store of pre-aggregated rows, and the API owns the counting semantics. | We own a small HyperLogLog implementation in .NET, since there is no official DataSketches port. |
| **Ertl's HLL estimator** | Accurate from 1 to billions without HLL++ bias tables, so the class is small and easy to own. ~0.81% standard error at p = 14 (16 KiB). | The Spark roll-up job must write the same register layout (documented in `HyperLogLog`). |
| **Labelled answers** (`status`, `accuracy`, `freshnessSeconds`) | Provisional numbers can go *down* at T+1, because the bot model and late events are applied then. Clients must be able to tell. | Two numbers to explain to users. |
| **404, not 403, for other tenants' campaigns** | Campaign ids can't be enumerated across tenants. | Debugging a "missing" campaign needs the tenant context. |
| **Controllers (not minimal APIs)** | Read-heavy and cached, with rich model binding, validation and OpenAPI annotations. Follows the design's code sample. | Slightly more overhead than minimal APIs, which doesn't matter behind a cache. |
| **Decorator for resilience** | Timeouts and retries are cross-cutting; one wrapper covers every adapter. Retries are safe because every call is a read. | |
| **Reject archive + live in one range** | Exact warehouse distincts can't be merged with HLL. Returning a wrong number would be worse than a clear 400. | Callers split such ranges, which is an open question for the business. |

---

## 6. Multi-tenancy and security

| Layer | Control |
|---|---|
| **Gateway** | Amazon API Gateway JWT authorizer and per-tenant usage plans (rate limits). |
| **Service: authentication** | JWT is validated **again** in-service (defence in depth): issuer, audience, signature, lifetime. In production keys come from the Cognito JWKS (`Auth:Authority`). |
| **Service: authorisation** | Policy `insights-reader`: authenticated, valid `tenant_id` claim, `insights:read` scope. |
| **Service: tenant source** | `User.TenantId()` reads the claim only. The URL and query never carry a tenant. |
| **Service: ownership** | `ICampaigns.OwnedByAsync` runs before any data read. A foreign campaign returns 404, and **no rows are read** (a unit test checks this). |
| **Cache** | Every key starts with `insights:v1:{tenant}:`, so one tenant's entry can never satisfy another tenant's request. |
| **Lakebase** | Each query runs in a read-only transaction that calls `set_config('app.tenant_id', <tenant>, is_local => true)`. `FORCE ROW LEVEL SECURITY` policies filter every table on it. `is_local` means a pooled connection never carries a tenant into the next request. |
| **SQL warehouse** | Unity Catalog row filters on the service principal. Values go in as named statement parameters, and the configured schema name is validated as an identifier. |
| **Input** | `[Required]` dates, typed enums, a max `tz` length, a strict campaign id pattern, a 25-month range limit and a 1,000-point series limit. |

---

## 7. Performance and reliability

- **No raw events at request time.** A query reads a small, bounded set of pre-aggregated rows: about 35 day rows + ≤ 24 hour rows + ≤ 60 minute rows for the worked example. Each read is a primary-key range scan.
- **Parallel segment reads.** Day, hour and minute reads run concurrently.
- **Two-level caching.** Redis is shared by all pods (5 s for live answers, 24 h for final ones). **SingleFlight** collapses identical concurrent misses on each pod into one query, so a dashboard refresh storm turns into one database read.
- **Fails soft.** Every Lakebase attempt has a 500 ms timeout, warehouse attempts have 5 s, and each gets 2 jittered retries. On failure the last cached answer (kept for 15 minutes past its TTL) is served as `status: "stale"`. Only when nothing is cached does the API return 503.
- **Cache failures are non-fatal.** If Redis is down, requests go to the stores instead of failing.
- **Shared computation isn't tied to one caller.** A client that disconnects doesn't cancel the work other waiting clients depend on.
- **Shed load in order:** report downloads first, then historical (warehouse) queries, never live queries. The separate warehouse timeout makes this a configuration change.

---

## 8. Data model (Lakebase)

See [`db/lakebase-schema.sql`](db/lakebase-schema.sql).

| Table | Kept | Key | Written by |
|---|---|---|---|
| `campaign_minute` | 48 h | `(tenant_id, campaign_id, metric, minute)` | streaming roll-up job (idempotent upsert) |
| `campaign_hour` | 35 days | `(tenant_id, campaign_id, metric, hour)` | streaming roll-up job |
| `campaign_day` | 13 months | `(tenant_id, campaign_id, metric, day)`; also `day_start_utc`, `bitmap`, `hll`, `uniques`, `events` | nightly Lakeflow reconcile job |
| `campaigns` | n/a | `(tenant_id, campaign_id)` | catalog CDC |
| `tenant_config` / `reconcile_status` | n/a | `tenant_id` | control plane / reconcile job (provides `time_zone`, `last_final_day` = F) |

The Delta gold tables read for ranges older than 13 months are `campaign_customer_day` (one row per customer per day, so `COUNT(DISTINCT)` is exact) and `campaign_day_totals`.

---

## 9. Configuration

| Key | Default (prod / dev) | Description |
|---|---|---|
| `Storage:Provider` | `Lakebase` / `InMemory` | Data adapters. |
| `Lakebase:ConnectionString` | | **Read replica** endpoint. Credentials come from Secrets Manager or an OAuth token. |
| `Lakebase:CommandTimeoutSeconds` | `2` | Server-side statement timeout. |
| `Lakebase:SettingsCacheDuration` | `00:01:00` | In-memory cache for the tenant zone and F. |
| `Databricks:Host` / `WarehouseId` / `Token` / `GoldSchema` | | SQL warehouse for the archive tier. The token comes from Secrets Manager. |
| `Cache:Provider` | `Redis` / `Memory` | Cache adapter. |
| `Cache:RedisConnectionString` | `localhost:6379` | ElastiCache endpoint (`ssl=true` in AWS). |
| `Resilience:RollupAttemptTimeout` | `00:00:00.500` | Per attempt, Lakebase. |
| `Resilience:ArchiveAttemptTimeout` | `00:00:05` | Per attempt, warehouse. |
| `Resilience:MaxRetries` | `2` | Read retries. |
| `Insights:StaleWindow` | `00:15:00` | How long an expired answer stays available as a `stale` fallback. |
| `Insights:Retention:*` | 48 h / 35 d / 13 mo / 25 mo / 1000 / 5 s / 24 h | Tier retention, max range, max series points, cache TTLs. |
| `Auth:Authority` | Cognito URL / unset | OIDC authority (production). |
| `Auth:Audience` / `Issuer` | `insights-api` / `retail-media-dev` | |
| `Auth:DevSigningKey` / `EnableDevTokenEndpoint` | unset / dev key, `true` | **Development only.** |
| `OTEL_EXPORTER_OTLP_ENDPOINT` | unset | Turns on the OTLP export. |

---

## 10. Observability

| Signal | What | Alert (from the design) |
|---|---|---|
| **Traces** | ASP.NET Core and HttpClient (warehouse) spans plus `insights.unique_customers` (tenant, campaign, metric). | |
| `http.server.request.duration` per route | Latency and errors per endpoint. | **SLO burn on p99 150 ms / 99.9%** |
| `insights.cache.requests{result=hit\|miss\|stale}` | Cache hit ratio; stale serving means a store is failing. | Rise in stale results |
| **Logs** | JSON with `TraceId`, `SpanId`, tenant and campaign. Source-generated `LoggerMessage` on the service. | |
| **Canary** | `freshnessSeconds` in responses together with collector canary events gives true end-to-end freshness. | Freshness p95 > 5 s |

---

## 11. Testing

```powershell
dotnet test
```

| Suite | Covers |
|---|---|
| `UnitTests/Domain/QueryPlannerTests` | The design's worked example (exact segments), each row of the range table, final and live modes, archive routing and the archive + live refusal, the **IST half-hour boundary**, **DST days of 23 h and 25 h**, custom time zones, hourly retention, invalid ranges, cutting at *now*. |
| `UnitTests/Domain/SketchTests` | HLL accuracy at 1k, 50k and 500k (within 3 standard errors), the {A,B} ∪ {B,C} = 3 example, idempotent merge, serialisation, bitmap union. |
| `UnitTests/Domain/InsightAggregatorTests` | Merge vs sum, exact union for final plans, freshness, bucketing into local days. |
| `UnitTests/Application/InsightServiceTests` | Labelled answer, **another tenant's campaign returns null with zero data reads**, cache hit, **stale on failure**, 503 path, **20 concurrent identical requests → one read per segment**, invalid time zone. Plus a SingleFlight edge case: a cancelled caller doesn't leak the entry. |
| `IntegrationTests` | The real pipeline with JWTs: 401 without a token, all three metrics with the documented shape, **tenant B gets 404 for tenant A's campaign, the same response as a missing one**, final mode, daily series, problem details with `code`, model validation, unknown metric. |

---

## 12. Build and deployment

```powershell
docker build -t insights-api:local .
```

```powershell
docker run -p 8080:8080 -e ASPNETCORE_ENVIRONMENT=Development insights-api:local
```

In production it runs on EKS behind **API Gateway → ALB**, with the HPA scaling on load and reads spread over Lakebase replicas. The image is the same in every tenant tier; Argo CD deploys one Helm release per namespace with that tenant's values.

---

## 13. Production hardening and next steps

- **Roaring bitmaps** behind `CustomerBitmap`: same contract, much smaller day rows.
- **Small-audience suppression.** Hide series points with fewer than 50 customers, a privacy rule from the design, as a configurable threshold in `InsightAggregator`.
- **Distributed request coalescing** with a short Redis lock, if per-pod SingleFlight isn't enough at peak.
- **OpenAPI security scheme** and a UI (Scalar or Swagger) for API consumers.
- **Integration tests against a Lakebase branch** to prove RLS end to end (tenant A can't read tenant B even with a forged predicate), plus a k6 load-test gate at p99 < 150 ms.
- **Per-tenant attribution window and freshness tiers** (5 s premium, 60 s standard), read from `tenant_config`.
