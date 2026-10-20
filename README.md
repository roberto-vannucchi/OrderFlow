# OrderFlow

A .NET portfolio project — a deliberately simple domain (orders) paired with a technology-rich stack: CQRS, messaging, caching, observability.

## Architecture

Synchronous flow (HTTP request):

```
HTTP client
        │
        ▼
┌────────────────┐
│      Api       │
└────────────────┘   HTTP endpoints
        │
        ▼
┌────────────────┐
│  Application   │
└────────────────┘   CQRS (Wolverine) + Mapster
        │
        ▼
┌────────────────┐
│ Infrastructure │
└────────────────┘   domain + EF Core
        │
        ▼
┌────────────────┐
│   PostgreSQL   │
└────────────────┘
```

Asynchronous flow, triggered by Application after an order is created:

```
┌────────────────┐
│  Application   │
└────────────────┘   publishes OrderCreated
        │
        ▼
┌────────────────┐
│    RabbitMQ    │
└────────────────┘   same process also consumes
        │
        ▼
┌────────────────┐
│     Redis      │
└────────────────┘   order-by-status cache, refreshed
                      by the consumer, no TTL
```

`OrderStatusChanged` (published by `ConfirmOrder`, `CancelOrder`, and `CompleteOrder`) follows this same flow — the consumer refreshes both the old and new status caches on every transition, keeping the read model in sync without touching the write path.

## Stack

- **.NET 10** / C#
- **PostgreSQL** via Docker Compose
- **EF Core 10** + Npgsql, explicit mapping via Fluent API (`IEntityTypeConfiguration`)
- **Wolverine** — CQRS (Command/Query handlers) and messaging in a single open-source framework
- **Mapster** — DTO ↔ Command/Domain mapping, convention-based and explicit (`IRegister` + `Scan`)
- **RabbitMQ** — async queue, message-driven cache refresh
- **Redis** — read cache for orders by status, kept fresh by the queue consumer (no TTL, event-driven only)
- **Serilog + Loki + Grafana** — structured JSON logs, request-scoped `CorrelationId` enrichment, queried via LogQL in Grafana Explore
- **Keycloak + JWT Bearer** — OAuth2/OIDC authentication, mutating endpoints require a valid access token
- **OpenTelemetry** (planned) — tracing/metrics, dashboarded in the same Grafana instance already running for logs
- **Testcontainers** (planned) — integration tests against real Postgres/RabbitMQ

## Roadmap

### Done

- [x] Solution structure (`.slnx`, `src/Api`, `src/Application`, `src/Infrastructure`)
- [x] `Order` domain model — rich model (private setters, factory method, business rules enforced through methods)
- [x] Explicit EF Core mapping (table/column names, decimal precision, enum conversion, index)
- [x] Postgres via `docker-compose.yml` with a persistent volume
- [x] First migration applied, end-to-end round trip validated (temporary endpoint)
- [x] Git repository + GitHub set up
- [x] CQRS with Wolverine — real `CreateOrder` (Command) and `GetOrder` (Query), replacing the temporary endpoints
- [x] DTO ↔ Command/Domain mapper with Mapster — convention-based and explicit mapping (`OrderReference` computed via `IRegister`)
- [x] Async queue (RabbitMQ via Wolverine's transport) — `OrderCreated` published on order creation, consumed by the same process
- [x] Redis read cache — `GetOrdersByStatus` refreshed by the queue consumer, no TTL (demonstrates the pattern; the project's data volume doesn't call for a real performance win)
- [x] Full order lifecycle — `ConfirmOrder`/`CancelOrder`/`CompleteOrder` commands (`Pending → Confirmed → Completed`, `Cancelled` from any non-completed state) + `OrderStatusChanged` event, keeping both the old and new status caches in sync on every transition
- [x] Interactive API docs (Scalar) — UI on top of the existing `/openapi/v1.json`, replacing manual `curl` testing
- [x] Structured logging — Serilog, enriched with a request-scoped `CorrelationId` via custom middleware, shipped to Loki and queried through Grafana Explore (LogQL)
- [x] Global exception handling (`IExceptionHandler`) + Problem Details (RFC 7807) — domain errors (`InvalidOperationException`) map to `400`, malformed requests (`BadHttpRequestException`) map to their own status, everything else falls back to `500`; replaces the raw connection aborts/stack traces clients used to see
- [x] Authentication — JWT Bearer validated against Keycloak (realm `orderflow`, client `orderflow-api`); all mutating endpoints (`POST /orders*`) require a valid token, reads stay public (not ASP.NET Core Identity — see technical decisions below)

### Planned

- [ ] Observability — OpenTelemetry (traces, metrics), dashboarded in the same Grafana instance already used for logs
- [ ] Resilience — Polly (retry/circuit breaker) on the queue consumer
- [ ] Integration tests with Testcontainers (real Postgres/RabbitMQ, no mocks)
- [ ] CI — GitHub Actions (build, test, publish image)
- [ ] Full containerization via Docker Compose (API + infra in a single `up`)
- [ ] AI assistant configuration in the repo (`CLAUDE.md` / `.github/copilot-instructions.md`) — project context documented for AI tools (Claude, Copilot, Cursor)
- [ ] AI-powered feature inside the application (LLM integration) — exact scope TBD
- [ ] Public deployment (Fly.io/Render/Azure free tier) — live interactive API docs
- [ ] Health checks (`/health`) — Postgres/RabbitMQ liveness, wired into Docker healthcheck
- [ ] ADRs (`docs/adr/`) — technical decisions formalized as numbered Architecture Decision Records
- [ ] Visual README — embedded architecture diagram (Mermaid), API docs screenshots
- [ ] Dedicated Worker Service for the RabbitMQ consumer — decouples API scaling (request volume) from consumer scaling (processing volume), the competing-consumers pattern
- [ ] Horizontal scale-out demo — multiple Api replicas behind a load balancer (nginx/YARP) in Docker Compose, proving statelessness in practice, not just claiming it

## Technical decisions

### CQRS

Logical separation between writes and reads, same database (Postgres) for both:

- **Command side**: tracked `DbContext`, regular `SaveChanges`.
- **Query side**: `AsNoTracking()` + projection straight to a DTO, no tracking overhead.

**Natural next step**: physically split the write database (normalized) from the read database (denormalized, query-optimized), kept in sync via an async event published to the queue on every state change. Pairs well with Event Sourcing. Out of scope here given the operational cost of running two databases in sync, but it's the natural evolution if the domain ever needed read scale far beyond its write volume.

### Why the Redis cache has no TTL

The `orders:status:{status}` cache is fully event-driven: the queue consumer refreshes it on every `OrderCreated` event, so there's no reason to expire it on a timer — a TTL would just force an unnecessary Postgres read even when nothing changed. Trade-off: if an event were ever lost or failed silently, the cache would stay stale indefinitely with no self-healing. Acceptable here because the queue is the only writer and failures are visible in the RabbitMQ dead-letter queue.

### Cache refresh: full re-query vs targeted patch

On every status transition (`OrderCreated`, `OrderStatusChanged`), the consumer re-queries all orders for the affected status and rewrites the whole cache entry, instead of patching a single order in and out of the cached lists by Id.

A targeted patch would avoid two full table scans per event, but breaks down under real message-queue semantics:

- **Not atomic** — the cache entry is a single JSON blob behind `IDistributedCache`, so a patch means read-modify-write. Two events touching the same status concurrently would race and silently lose one of the writes.
- **Not idempotent** — RabbitMQ delivers at-least-once. A replayed patch either double-adds an entry or needs its own dedupe logic; a full re-query is naturally idempotent, since it's just a snapshot of current DB state.
- **Order-dependent** — with multiple competing consumers (see the Worker Service / scale-out items below), patches applied out of order would permanently corrupt the cache. Full re-query is order-independent by construction.

Acceptable trade-off at this project's scale. If cache size or query cost ever became a real bottleneck, the correct fix isn't patching the JSON list — it's switching that cache entry to a Redis Hash (`HSET`/`HDEL`, both atomic) keyed by order Id, which means dropping down from `IDistributedCache` to `IConnectionMultiplexer` directly.

### Why Loki/Grafana instead of ELK (Elasticsearch/Kibana)

Loki only indexes labels (e.g. `app=orderflow`), not full log content — cheap to run, filters fast by label then greps the matching chunks. Elasticsearch indexes every field of every log line, which is more powerful for free-text search but far heavier to operate (JVM, sharding, index templates). For a project this size, Loki's lighter footprint wins, and it shares the same Grafana instance already planned for OpenTelemetry metrics/traces — one pane of glass instead of separate tools per signal.

### Why Wolverine instead of MediatR/MassTransit

MediatR and MassTransit both moved to a commercial licensing model. Wolverine covers CQRS and messaging in a single open-source framework, with official `net10.0` support.

### Why Mapster instead of AutoMapper

AutoMapper (same author as MediatR) also went commercial. Mapster is genuinely open source, source-generator based (no runtime reflection overhead), with convention-based mapping and explicit `IRegister` configuration when property names diverge.

### Why not ASP.NET Core Identity

Too much scaffolding (its own tables, cookie-based by default) for what this project needs. JWT Bearer + Keycloak demonstrates real OAuth2/OIDC, closer to what production systems actually use.

### JWT validation: dev-only simplifications

Two `TokenValidationParameters`/`JwtBearerOptions` are intentionally relaxed for local dev, both called out explicitly rather than left as silent gaps:

- **`RequireHttpsMetadata = false`** — Keycloak runs plain HTTP locally (`start-dev`, no cert). In production this is never `false`; Keycloak would sit behind HTTPS and this flag would default back to `true`.
- **`ValidateAudience = false`** — Keycloak's default access token carries `aud: "account"`, not the client id, unless a client scope mapper is added. Acceptable with a single API behind the realm; with multiple APIs sharing one Keycloak instance, this should be tightened (add the mapper, validate the real audience) so one API's token can't be replayed against another.

Roles also need a small adapter: Keycloak puts them under a nested `realm_access.roles` claim, not the flat `role` claim ASP.NET Core's `[Authorize(Roles = ...)]` expects — a `JwtBearerEvents.OnTokenValidated` handler would need to re-map them into `ClaimTypes.Role` claims before role-based authorization works. Not wired up yet (current scope is "authenticated or not", no per-role checks).

## Running it (current state)

```bash
docker compose up -d          # starts Postgres, RabbitMQ, Redis, RedisInsight, Loki, Grafana, Keycloak
dotnet ef database update --project src/OrderFlow.Infrastructure --startup-project src/OrderFlow.Api
dotnet run --project src/OrderFlow.Api
```

Once it's up:

- API: `https://localhost:7048` (interactive docs via Scalar at `/scalar/v1`, raw OpenAPI spec at `/openapi/v1.json`)
- RabbitMQ management UI: `http://localhost:15672` (`guest`/`guest@123`)
- RedisInsight: `http://localhost:5540` (add the `redis:6379` database on first run — use the service name `redis`, not `localhost`, since it runs inside the same Docker network)
- Grafana: `http://localhost:3000` (`admin`/`admin` on first run) — add Loki as a data source (`http://loki:3100`, same-network service name) if not already configured, then query logs under Explore with `{app="orderflow"} | json`
- Keycloak: `http://localhost:8080/admin` (`admin`/`admin@123` on first run) — one-time setup: create realm `orderflow`, a confidential client `orderflow-api` (Standard flow + Direct access grants enabled), and a user with a non-temporary password, a first name, a last name, and a verified email (Keycloak's default User Profile requires all of those to log in — missing any of them surfaces as a generic `invalid_grant: Account is not fully set up`, not an obvious validation error)

Full setup instructions (observability, etc.) will be added as each remaining piece ships.
