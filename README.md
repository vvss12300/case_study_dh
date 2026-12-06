# Real-time Retail Media Insights Platform: reference implementation

This folder holds the code for the case study *"Design a real-time streaming platform for an online shopping network"*. It goes with the solution document `Retail_Media_Platform_Architecture_v5.pdf`.

The design has two services written in ASP.NET Core. Both are implemented here as **separate, independently buildable solutions**:

| Folder | Service | Role in the design | Docs |
|---|---|---|---|
| [`ingestion-collector/`](ingestion-collector/) | **Collector (Ingestion API)** | *Collect* stage. It accepts SDK and server events, validates them, pseudonymises ids and writes them to Kafka. It replies `200` only after Kafka acknowledges the events. | [README](ingestion-collector/README.md) |
| [`insights-api/`](insights-api/) | **Insights API** | *Serve* stage. It implements `GET /v1/ad/{campaignId}/clicks \| impressions \| clickToBasket` over the pre-aggregated roll-ups. The answers come from Lakebase, the SQL warehouse and Redis. | [README](insights-api/README.md) |

```mermaid
flowchart LR
    SDK[Web / app SDK<br/>Ad server<br/>Commerce] -->|HTTPS batch| C[Collector<br/><i>ingestion-collector</i>]
    C -->|acks=all, idempotent| K[(Kafka on MSK<br/>events.raw)]
    K --> S[Databricks<br/>Structured Streaming]
    S --> L[(Lakebase<br/>minute / hour / day roll-ups)]
    S --> D[(Delta Lake<br/>bronze / silver / gold)]
    L --> I[Insights API<br/><i>insights-api</i>]
    D -->|SQL warehouse, > 13 months| I
    R[(ElastiCache Redis)] <--> I
    I -->|JWT via API Gateway| U[Console / API clients / ad pacing]
```

The Spark jobs, Kafka, Lakebase and Delta Lake are infrastructure. They are not part of this code. Each service talks to them only through **ports** (interfaces), and each port has a real adapter and an **in-memory adapter**. So both services run on a laptop with **no infrastructure at all**.

---

## Quick start (about 2 minutes)

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download) (or later). Nothing else is required.

```powershell
# Terminal 1: collector on http://localhost:5080
dotnet run --project ingestion-collector/src/RetailMedia.Ingestion.Api
```

```powershell
# Terminal 2: Insights API on http://localhost:5090
dotnet run --project insights-api/src/RetailMedia.Insights.Api
```

```powershell
# Run every test in both solutions
dotnet test ingestion-collector; dotnet test insights-api
```

Each project has a `requests.http` file with ready-made calls. VS Code's REST Client, Visual Studio and Rider can all run it.

---

## Architecture choice

### What is used: Clean Architecture (ports and adapters)

Both services use the same four-layer structure. Dependencies point **inwards only**:

```mermaid
flowchart TB
    Api["<b>Api</b><br/>HTTP, auth, composition root"] --> App
    Infra["<b>Infrastructure</b><br/>Kafka, Lakebase, SQL warehouse, Redis, disk, in-memory"] --> App
    App["<b>Application</b><br/>use cases + ports (interfaces)"] --> Domain["<b>Domain</b><br/>business rules, no I/O, no frameworks"]
```

| Layer | Contains | Depends on |
|---|---|---|
| **Domain** | Value objects (`TenantId`, `CampaignId`), business rules (event rules, privacy, partition key), pure algorithms (query planner, HyperLogLog, aggregation) | nothing (BCL only) |
| **Application** | Use cases (`IngestEventBatchHandler`, `InsightService`), **ports** (`IEventPublisher`, `IInsightRepository`, `IInsightCache`...), options, telemetry | Domain |
| **Infrastructure** | **Adapters** that implement the ports: Kafka, disk spool, Lakebase (Npgsql), Databricks SQL, Redis, in-memory demo stores, the resilience decorator | Application |
| **Api** | Minimal API endpoints or controllers, JWT, rate limiting, problem details, OpenTelemetry, DI wiring | Application + Infrastructure (only to wire DI) |

**Why it fits this design:**

1. **The design document asks for it.** It says the API reads storage through a repository interface, so moving from Lakebase to ClickHouse changes one adapter, not the business logic. In this code that statement is literally true. `IInsightRepository` has a Lakebase adapter, a SQL warehouse adapter and an in-memory adapter, and `InsightService` cannot tell them apart.
2. **The rules that matter are pure and easy to test.** The planner decides how a range splits at F, how it maps to tiers, how time zones and DST are handled, and how answers are labelled. It has no dependencies, so more than a dozen unit tests cover it without a database. The same holds for the sketches, privacy hashing and validation.
3. **Infrastructure decisions stay reversible.** You can swap Kafka for Kinesis, Redis for in-process caching, or JSON for Protobuf. Each swap is a new adapter plus a DI change.
4. **Every cross-cutting concern lives in one place.** The resilience decorator adds timeouts and retries. Telemetry uses BCL `ActivitySource` and `Meter`. Tenant scoping uses the RLS transaction. None of it leaks into business code.

### Other architectures considered, and my recommendation

| Option | What it would look like here | Verdict |
|---|---|---|
| **Clean / Hexagonal** (chosen) | Four projects; ports in Application, adapters in Infrastructure | **Best fit for the Insights API.** That service has real domain logic: tiered planning, sketch merging, freshness labelling and three stores. Clean and Hexagonal are the same idea under two names; Clean just adds an explicit Domain layer. |
| **Vertical Slice** | One project, one folder per feature (`Features/Collect/Endpoint + Handler + Validator`) | **A strong alternative for the Collector.** It has one feature and a thin domain, so four projects are more structure than it strictly needs. A single-project vertical slice that keeps the `IEventPublisher` and `IEventSpool` ports would be just as clean and has less indirection. I kept Clean Architecture so both services look alike to the team and an engineer can move between them. If the collector stays a single-endpoint service, this is the first simplification I'd make. |
| **Classic N-tier** (Controller → Service → DAL) | Services call `NpgsqlConnection` and Kafka directly | Not recommended. It ties the business logic to Lakebase and Kafka, which contradicts the "exit to ClickHouse" plan, and the planner could only be tested against a real database. |
| **CQRS + MediatR** | Commands and queries dispatched through a mediator pipeline | Not needed. Both services are already split by direction: the Collector only writes and the Insights API only reads. A mediator adds a dependency and indirection on a hot path for no gain. |
| **Microservices per metric** | Separate services for clicks, impressions and click-to-basket | No. The three metrics share tables, plan and code, and the design says so. Only an enum value differs. |

**In short:** keep Clean Architecture for the **Insights API**. For the **Collector**, Clean Architecture is fine and consistent, and a lighter vertical slice is a reasonable alternative. In both cases the ports and adapters at the edges are what deliver the design's promises.

---

## How the code maps to the solution document

| Design document (page) | Where in the code |
|---|---|
| Ingestion path: reply under 50 ms, never lose an acknowledged event (p. 4) | `IngestEventBatchHandler`, `KafkaEventPublisher` (acks=all, idempotent, zstd), `FileEventSpool` + `SpoolReplayService` (spool, then 503) |
| Ingest security A–F (p. 2) | `SourceAuthenticator` (write key + origin, HMAC), `EventValidator` (schema, consent), `IdentityHasher` / `IpTruncator` (privacy), Kestrel body limit + per-tenant rate limiter |
| Partitioning by tenant + user (p. 4, p. 9) | `PartitionKey` |
| Which data answers which range (p. 6) | `QueryPlanner` |
| Why sketches, not sums (p. 5) | `HyperLogLog`, `CustomerBitmap`, `InsightAggregator` |
| Controller → Service → Planner → Repository → Adapters (p. 7) | `InsightsController` → `InsightService` → `QueryPlanner` → `IInsightRepository` → `LakebaseStore` / `DatabricksSqlArchiveStore` / `DemoDataStore` |
| Tenant from the token; 404, not 403; fails soft; strict input; observable (p. 7) | `AuthSetup`, `InsightService`, `ResilientInsightRepository`, `InsightQuery` validation, `InsightsTelemetry` |
| Lakebase tables and row-level security (p. 6, p. 10) | `insights-api/db/lakebase-schema.sql`, `LakebaseStore.InTenantTransactionAsync` |
| Logging and monitoring (p. 8) | `ObservabilityExtensions` in each Api project (JSON logs, OTLP traces and metrics), health endpoints |
| Same Docker image everywhere (p. 10, p. 11) | `Dockerfile` in each project |

---

## Repository layout

```
code/
├── README.md                     <- this file
├── ingestion-collector/          <- solution 1: Collector
│   ├── RetailMedia.Ingestion.slnx
│   ├── src/
│   │   ├── RetailMedia.Ingestion.Domain/
│   │   ├── RetailMedia.Ingestion.Application/
│   │   ├── RetailMedia.Ingestion.Infrastructure/
│   │   └── RetailMedia.Ingestion.Api/
│   ├── tests/ (UnitTests, IntegrationTests)
│   ├── Dockerfile, requests.http, README.md
└── insights-api/                 <- solution 2: Insights API
    ├── RetailMedia.Insights.slnx
    ├── src/ (Domain, Application, Infrastructure, Api)
    ├── tests/ (UnitTests, IntegrationTests)
    ├── db/lakebase-schema.sql
    ├── Dockerfile, requests.http, README.md
```

**Shared code.** The design says both services share one .NET codebase and set of libraries. You asked for separate projects, so the small amount of common code is duplicated on purpose: `TenantId` and the observability setup. That keeps each solution self-contained. The natural next step is a versioned internal NuGet package, for example `RetailMedia.BuildingBlocks`, that both solutions reference.

## Quality gates in both solutions

- `net10.0` (LTS), nullable reference types, `latest-recommended` analyzers, **0 warnings**.
- XML documentation on public types and members, explaining *why* as well as *what*.
- Unit tests for domain and application logic, and integration tests through the real HTTP pipeline using `WebApplicationFactory`.
- Source-generated `LoggerMessage` logging and `System.Text.Json` on the hot paths.
