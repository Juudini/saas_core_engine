# Software Design Document — SaaS Multi-Tenant Isolation Engine

## 1. Purpose and scope

This document describes the design of a Database-per-Tenant multi-tenancy
building block for .NET 10 SaaS products. It is the reference for every design
decision implemented in this repository, organized by the same 11 milestones
(Hito 0 through Hito 10) used to build it incrementally, each ending in a
verified green build/test state before the next began.

The engine provides:

- Dynamic, per-tenant database connection resolution (Database-per-Tenant, not
  a shared schema with a tenant discriminator column), with per-tenant
  connection pools, credential indirection and coordinate validation.
- JWT-based authentication with a `tenant_id` claim cross-checked against the
  resolved tenant, closing the "confused deputy" gap where a valid token for
  tenant A is replayed against tenant B's subdomain/header.
- Plan-based feature flags and usage quotas, enforced per request.
- Resilience per tenant (timeout + circuit breaker), so one tenant's database
  outage cannot degrade any other tenant.
- A migration tool that sweeps all active tenants and applies pending EF Core
  migrations with per-tenant failure isolation.
- An operator-gated tenant lifecycle API (suspend/reactivate/plan change/
  credential rotation) that keeps the catalog, the audit log, the fleet-wide
  metadata cache and the connection pools consistent in one operation.

## 2. Core architectural decision: Database-per-Tenant

Two separate Postgres instances/clusters are used:

- **Central catalog** (`saas_catalog`): one physical database, holds `Plan`,
  `Tenant`, `PlanFeature`, `PlanQuota`, `TenantMigrationHistory`, `TenantEvent`.
  This is the only database the SaaS operator queries directly.
- **Tenants cluster**: one physical database per tenant (e.g. `tenant_acme`,
  `tenant_globex`), each running the same schema (`Customer`, `Product`,
  `Invoice`, `InvoiceLineItem`). Provisioning new tenant databases in this
  cluster is manual (`CREATE DATABASE` + a catalog row), then
  `Tools.DbMigrator` brings the schema up to date.

This was chosen over shared-schema-with-`TenantId`-column for **structural**
isolation: a bug in a `WHERE TenantId = ...` filter is a data leak; a bug that
tries to open a different tenant's *database connection* is caught by the
network/credential layer, not by application logic. See section 6 (isolation
guarantees) for how this is enforced and tested.

No domain entity in the tenant schema (`Customer`, `Product`, `Invoice`,
`InvoiceLineItem`) has a `TenantId` column — this is enforced by a reflection-based
structural test (`NoTenantIdColumnTests`) that fails the build if anyone adds one.

## 3. Request pipeline and tenant resolution

Order is normative:

```
UseHttpsRedirection()
UseAuthentication()      // populates HttpContext.User
UseTenantResolution()    // resolves tenant key, cross-checks JWT claim, sets ICurrentTenantContext
UseAuthorization()
MapControllers()
```

`UseAuthentication()` must run before `UseTenantResolution()` because the
middleware reads the `tenant_id` claim from `HttpContext.User` for the
header/claim cross-check. Reversing this order would make the claim check
silently always pass (`User` would be unauthenticated, no claim ever present
to disagree with the header).

**Tenant key resolution** (`ITenantKeyResolver`): Header (`X-Tenant-Id`) or
Subdomain, composable via `CompositeTenantKeyResolver`. Header is checked
first.

A repeated `X-Tenant-Id` header does not resolve (two values would otherwise be
comma-joined into a single bogus key). When header and subdomain both resolve
but *disagree*, the higher-precedence source wins and the disagreement is
logged; `RejectAmbiguousTenantSources` turns that into a 400 instead. It is off
by default because rejecting breaks a legitimate shape — an API served at a
fixed hostname with subdomain resolution also enabled reads every header-based
request as that hostname disagreeing with the header. Preferring one source is
safe because the header alone grants nothing: the JWT claim must still match
whichever key was resolved.

**Rejection matrix** (`TenantResolverMiddleware`), in evaluation order:

| Condition | Status |
|---|---|
| No tenant key resolvable (no header, no subdomain, conflicting sources) | 400 |
| Tenant key fails `MultiTenancy:TenantKeyPattern` | 400 |
| JWT `tenant_id` claim absent, or different from the resolved key | 401 |
| Tenant key unknown to the store | 401 |
| Tenant status is Suspended/Archived | 403 |

The order is load-bearing. The claim check needs only the resolved *key*, so it
runs **before** the store lookup: an unauthenticated caller never reaches the
catalog. That matters because unknown keys are deliberately not negative-cached
(section 5), so a pre-auth lookup would let anonymous traffic hammer the
catalog with random keys. The two 401s return byte-identical bodies so the
response cannot be used as a tenant-existence oracle, and carry
`WWW-Authenticate: Bearer` per RFC 7235.

`ICurrentTenantContext` is write-once per scope: once the claim check has
passed and the tenant is set, nothing downstream can repoint the request.

Exempt paths (`/health`, `/openapi`, `/api/dev/token`, `/api/admin`) bypass the
middleware entirely. Anything exempt carries no tenant context and must
therefore enforce its own authorization — `/health/tenants` and the admin API
both require the operator claim (section 12).

**Design constraint discovered during implementation**: ASP.NET Core
constructs middleware once from the *root* service provider, not per-request.
A middleware constructor cannot inject Scoped services (`ICurrentTenantContext`,
`ITenantStore`, `ITenantKeyResolver` are all Scoped) — doing so throws
"Cannot resolve scoped service from root provider" at host startup. The fix,
applied throughout this codebase for any custom middleware, is to resolve
Scoped dependencies from `context.RequestServices` inside `InvokeAsync`, never
from the constructor.

## 4. Dynamic per-tenant DbContext

- `ITenantCredentialProvider`: resolves credentials by `CredentialRef` (never
  the tenant's raw password stored in the catalog) and enforces a host
  allowlist before ever constructing a connection string — a compromised or
  malformed catalog row cannot be used to connect to an arbitrary host.
- `ITenantCredentialProvider` also validates the catalog-sourced database
  **name** against `TenantCredentials:DatabaseNamePattern`, not just the host
  against the allowlist — both coordinates come from the same row and deserve
  the same defense.
- `ITenantDataSourceProvider` (`PooledTenantDataSourceProvider`, Singleton):
  one `NpgsqlDataSource` per tenant, cached in a `ConcurrentDictionary` (default
  `MaxPoolSize` 20 via `MultiTenancyOptions.MaxPoolSizePerTenant`) — this is the
  connection-pool bulkhead: one tenant flooding its pool cannot starve another
  tenant's connections, because they are different pools entirely. Two details
  of the cache itself are load-bearing: entries hold a `Lazy<>` so concurrent
  first requests build exactly one data source (a bare `GetOrAdd(factory)` can
  run the factory on several threads and discard all but one — each discarded
  one being a live, undisposed pool), and each entry remembers the descriptor it
  was built from, so changed coordinates swap in a fresh source instead of
  freezing a tenant's first-seen host for the process lifetime.
- **The per-tenant bound is only half a bulkhead.** `MaxPoolSizePerTenant` caps
  each tenant; nothing caps their sum. At 20 connections and a few hundred
  tenants, one process can demand more than a Postgres cluster's
  `max_connections`, and the tenant that trips that ceiling takes down every
  tenant on the cluster — the cross-tenant failure the bulkhead exists to
  prevent. `MultiTenancyOptions.MaxTotalPoolSize` is the aggregate budget,
  enforced when admitting a tenant that does not yet hold a data source, and
  `TenantDataSourceReaper` returns capacity from tenants idle longer than
  `DataSourceIdleTimeout`. Reaping is also what keeps the cache from growing for
  the lifetime of a long-running process.
- `TenantDbContext`: base class taking a **non-generic** `DbContextOptions`.
  Any derived context (e.g. `BillingDbContext`) must take
  `DbContextOptions<TDerived>` and pass it to the base constructor. This is
  the standard EF Core pattern for extensible `DbContext` hierarchies —
  getting this wrong (having both base and derived class require the same
  generic `DbContextOptions<TenantDbContext>`) causes the derived type to
  silently never be resolvable via `AddDbContext<TDerived>`, a real bug found
  and fixed during Hito 5/Docker verification (see section 9).
- `AddTenantDbContext<TContext>(configuration)` must always be called with the
  most-derived concrete type the application actually consumes, never the
  base `TenantDbContext`.
- `ITenantDbContextFactory<TContext>`: for background work outside an HTTP
  request scope (used by `Tools.DbMigrator`), since there is no
  `ICurrentTenantContext` to resolve a tenant from in that context — the
  tenant is passed explicitly instead.

## 5. Three-layer tenant metadata cache

`CachedTenantStore` wraps whatever `ITenantStore` the host registers
(typically `EfCoreTenantStore` against the catalog):

1. **L1**: `IMemoryCache`, per-instance, short TTL (`MultiTenancyOptions.L1Ttl`,
   default 60s).
2. **L2**: `IDistributedCache` (Redis in production via
   `AddStackExchangeRedisCache`), shared across instances, longer TTL
   (`L2Ttl`, default 5 min).
3. **L3**: the real `ITenantStore` (catalog database).

Unknown tenants are never cached negatively (a typo'd tenant key should not
poison the cache for the correct key later). This is what makes the middleware's
check order (section 3) matter: unauthenticated requests must be rejected before
the lookup, or unknown keys become an uncached path to the catalog.

L2 is an optimization, never an availability dependency: Redis read/write
failures are logged and swallowed, degrading to catalog reads — the same
behavior as running with no Redis configured. Letting them escape turned an
optional cache into a fleet-wide outage for every tenant.

Catalog reads are **single-flighted per tenant key**. Without that, the instant a
popular tenant's entry expires every concurrent request for it misses together
and stampedes L3 — the load spike arriving exactly when the cache was supposed to
be shielding the database. The gate map holds only keys currently being looked
up, so probe traffic with garbage keys cannot grow it.

**Invalidation**: `RedisTenantCacheInvalidator` uses Redis Pub/Sub on channel
`tenant:invalidate`. When any API instance suspends/updates a tenant, it
publishes an invalidation; every instance (including the publisher) evicts
its local L1 entry. Without this, a horizontally-scaled API fleet could keep
serving a suspended tenant from L1 on other instances for up to `L1Ttl`.

Two composition rules make that actually work:

- The Pub/Sub **subscription** belongs to `TenantCacheInvalidationListener`, a
  singleton hosted service — not to `CachedTenantStore`. The store shares the
  lifetime of the store it decorates (Scoped, EF-backed), so subscribing from
  its constructor added a dead callback per request and its `Dispose` tore down
  the shared subscription at the end of the first one.
- The **producer** is `TenantLifecycleService` (section 12), reached through
  `ITenantCacheControl`. Without a caller, invalidation is unreachable code and
  a suspension only takes effect when the TTL expires.

Caching is entirely optional: without a configured `Redis:ConnectionString`,
`ITenantStore` resolves directly against the catalog on every request — still
correct, just without the cache layer. This keeps `dotnet run` usable without
any Docker dependency for local iteration.

## 6. Isolation guarantees (the core acceptance criterion)

Zero-leakage is verified, not just designed, via
`ZeroLeakageIsolationTests` — two *real*, simultaneous Postgres containers
representing two tenants:

- Data created under tenant A is invisible to tenant B: an empty list from
  tenant B's `GET` endpoint, **and** a `404` (not `403`, not a silent empty
  result) on an exact-GUID lookup of tenant A's resource from tenant B. `404`
  rather than `403` matters: a `403` would confirm the resource *exists*
  somewhere, leaking existence information across tenants.
- Two tenants can use the same business key (e.g. the same customer `TaxId`)
  without a unique-constraint collision, because they are different physical
  databases — this is impossible to get wrong the way a shared-schema unique
  index scoped incorrectly could.

`NoTenantIdColumnTests` is a reflection-based structural guard: it asserts no
domain entity (`Customer`, `Product`, `Invoice`, `InvoiceLineItem`) ever
declares a `TenantId` property, plus a meta-test that scans the whole
`Domain` namespace so a newly added entity cannot silently bypass the guard.

## 7. Feature flags and quotas

Bespoke `IFeatureFlagService`/`PlanFeatureFlagService`, not
Microsoft.FeatureManagement — that library targets rollout/config-driven
flags; this system's entitlements are subscription-plan-driven and already
materialized on `TenantInfo.Features`/`Quotas` from the catalog (via the plan
join), so a custom O(1) set/dictionary lookup is simpler and avoids an
unrelated abstraction.

- `[RequiresFeature("invoices.export.pdf", RequiredPlan = "pro")]`
  (`IAsyncAuthorizationFilter`) gates an endpoint. Denial is always `403` with
  `{featureKey, requiredPlan}` in the body — **never `404`**, per the design
  goal that a plan upgrade prompt needs the endpoint to be observably present,
  just gated.
- Quotas (`invoices.per_month`) are checked before mutating anything; a limit
  of `-1` means unlimited. Quota usage is counted per calendar month by
  business date (`IssueDate`), distinct from the sequential invoice `Number`,
  which is a lifetime counter used only for human-readable numbering.

## 8. Resilience and observability

- `ITenantResiliencePipelineProvider`: one Polly v8 `ResiliencePipeline` per
  tenant — `AddCircuitBreaker` (`FailureRatio=0.5`, `MinimumThroughput=4`,
  `SamplingDuration=30s`, `BreakDuration=15s`) **wrapping** `AddTimeout(3s)`.
  All five values are configurable under `MultiTenancy:Resilience`. A failing
  tenant's database trips only *that* tenant's circuit — this is the resilience
  half of the bulkhead described in section 4; the pool bulkhead stops one
  tenant from starving another's connections, the circuit breaker stops one
  tenant's outage from blocking request threads across the fleet.

  **The strategy order is load-bearing.** The breaker must be the outer
  strategy so that `TimeoutRejectedException` from the inner timeout passes
  through it and counts as a failure. With timeout outermost, the classic
  black-holed-host case — where a connect attempt never returns and Polly's
  timeout is the *only* failure signal — could never trip the circuit, and
  every request paid the full attempt timeout forever.
- `TenantResilienceConnectionInterceptor` runs connection-open (both the async
  and sync overloads; sync EF paths use `ConnectionOpening`, not
  `ConnectionOpeningAsync`) inside the tenant's pipeline. Commands are not
  executed inside the pipeline, but their failures are recorded into the same
  breaker afterwards, because a pooled connection can already be open when the
  database goes down — the failure then surfaces on the next command, not on
  `OpenAsync`.
- **Not every failure is an outage.** `TenantDatabaseFailureClassifier` is the
  single authority for "is this database unreachable?", used by both the
  interceptor (what feeds the breaker) and the 503 handler (what maps to
  `503 Service Unavailable`). `PostgresException` derives from
  `NpgsqlException`, so a naive type check counts a unique-constraint violation
  as an outage: a handful of ordinary duplicate-key inserts could open a
  tenant's circuit and take it offline for `BreakDuration`, while clients were
  told to retry a request that can never succeed. Only infrastructure SQLSTATEs
  (`08` connection, `53` resources, `57` operator intervention, `58` system),
  non-Postgres `NpgsqlException`s (socket/TLS/pool), timeouts, and open circuits
  count. Client cancellation is rethrown, not relabeled as a tenant outage.
- `/health/live`: zero checks, ever — must never depend on any database, so a
  tenant outage (or even a catalog outage) cannot flip process liveness.
- `/health/ready`: catalog reachability only. If the catalog is down, no
  tenant can be resolved at all, so this correctly gates readiness; individual
  tenant databases are deliberately *not* part of readiness (one tenant's
  outage must not take the whole fleet out of the load balancer).
- `/health/tenants`: observability only (per-tenant circuit state), never
  gates readiness or liveness. It enumerates every tenant key and status — the
  SaaS's entire customer list — so it requires the operator claim. Being under
  the resolution-exempt `/health` prefix, that authorization is the only thing
  between it and the internet.
- Every log line, once a tenant is resolved, is scoped with `TenantKey` for
  cross-tenant log correlation/filtering.

**Design note on exception unwrapping**: Npgsql.EntityFrameworkCore.PostgreSQL
wraps transient connection failures in `InvalidOperationException`, with the
real `NpgsqlException` as `InnerException`. Any exception handler that decides
"is this a tenant-database-unavailable situation" must walk the
`InnerException` chain, not pattern-match the outer exception type directly.

## 9. Known implementation lessons (bugs found during real execution)

Several issues were only detectable by running real Postgres/Docker
infrastructure, not by compiling or unit testing with fakes:

1. **Partial index filter casing**: a `HasFilter("status = 'Active'")` used
   lowercase, but the actual physical column (no snake_case convention
   applied to the catalog context) is `"Status"` — Postgres rejected the
   filter at migration-apply time with `column "status" does not exist`.
2. **Base/derived DbContext generic mismatch** (see section 4): registering
   `AddTenantDbContext<TenantDbContext>` (the base type) instead of
   `AddTenantDbContext<BillingDbContext>` (the concrete type the controllers
   actually inject) meant `BillingDbContext` was never in the DI container —
   every business endpoint returned `500`. Compilation did not catch this;
   only an end-to-end request against a real database did.
3. **Exception unwrapping** (see section 8): the handler needed to walk
   `InnerException`, not match the outer wrapper type.
4. **Missing `IMemoryCache` registration**: `CachedTenantStore`'s L1 layer
   depends on `IMemoryCache`, but no code path explicitly called
   `AddMemoryCache()` - it happened to be present transitively in every
   `dotnet run` and `WebApplicationFactory`-based test host exercised so far,
   masking the gap. It only surfaced as `Unable to resolve service for type
   'IMemoryCache'` when the **containerized** `api` service (built from the
   Dockerfile, run via `docker compose up api`) started with
   `Redis:ConnectionString` set and tried to activate `CachedTenantStore` for
   the first time. Fixed by adding an explicit `AddMemoryCache()` call
   alongside the Redis/L2 registration in `Program.cs`.

The general lesson: **Testcontainers-backed integration tests against real
Postgres are load-bearing, not decorative** — every bug above passed
compilation and would have passed any test using an in-memory or mocked
database provider.

## 10. Tools.DbMigrator

A standalone console tool, not part of the API process, run on demand
(manually, or from a deploy pipeline):

- Reads active tenants from the catalog, optionally filtered by `--tenant <key>`.
- Processes tenants concurrently (`--parallelism`, default 4) via
  `Parallel.ForEachAsync`.
- Builds tenant connection strings through the **same `ITenantCredentialProvider`
  as the API**, so the host allowlist, database-name pattern and `CredentialRef`
  indirection all apply. It takes no credential switches: a password on the
  command line lands in shell history and `ps`, and assembling connection
  strings straight from catalog rows reopened exactly the tampered-row attack
  section 4 exists to close.
- Takes a Postgres advisory lock before migrating, so two concurrent migrator
  runs (e.g. overlapping deploys) cannot race on the same tenant database. Two
  properties matter: the key is a **stable** SHA-256-derived value, because
  `Guid.GetHashCode()` is randomized per process — two runs computed different
  keys for the same tenant and never excluded each other — and acquisition
  polls `pg_try_advisory_lock` up to `--lock-timeout` rather than blocking
  inside `pg_advisory_lock`, where contention hit the command timeout and was
  recorded as a spurious `Failed` for a perfectly healthy tenant. Contention
  reports `Skipped`; the lock is released explicitly rather than relying on a
  pooled-connection reset.
- `--command-timeout` (default 300s) keeps long DDL from timing out mid-batch,
  which is the partial-migration state below that this tool cannot repair.
- `--dry-run` reports pending migrations without applying anything and without
  writing to `tenant_migration_history`.
- One tenant's migration failure (including a connection failure) is recorded
  as `Failed` in `tenant_migration_history` without aborting the sweep for
  other tenants. Each outcome is written **as that tenant finishes** — a single
  end-of-run batch lost the whole audit trail to a crash or one bad row, after
  the schema changes had already been applied — and records the full
  inner-exception chain, since EF/Npgsql wrap the real cause. A successful run
  stamps `Tenant.SchemaVersion` so the catalog can answer "what schema is this
  tenant on?" without connecting to it.
- Exit codes: `0` success, `1` any tenant failed *or* `--tenant` named a key
  that is not an active tenant (which previously exited `0` and green-lit a
  deploy that migrated nothing), `2` invalid command line. Unknown switches are
  rejected rather than ignored — a `--dry-runn` typo used to perform a real
  migration of every tenant.
- **Known limitation**: EF Core 10 removed the single-transaction-per-migration-batch
  behavior present in EF 9. This tool's failure isolation is *only* between
  tenants (one tenant failing does not stop others) — it does **not** protect
  a single tenant from ending up with a partially-applied migration batch if
  one of several pending migrations fails mid-way. A `Failed` outcome should
  be read as "inspect this tenant's actual schema state", not "nothing was
  applied to this tenant".

## 11. Local development infrastructure (docker-compose)

- `postgres-central` (port 5433): the catalog.
- `postgres-tenants` (port 5434): a single Postgres instance hosting the two
  demo tenant databases (`tenant_acme`, `tenant_globex`), created by
  `docker/postgres-tenants/init/01-create-tenant-databases.sh` on first boot,
  each with the `citext` extension enabled.
- `redis`: backs the L2 tenant cache and the Pub/Sub invalidation channel.
- `api`: built from the existing `Dockerfile`, depends on all three above
  being healthy.

The demo tenants' `DbHost` is a seeding **parameter**
(`CatalogSeed:TenantDbHost`), which compose sets to `postgres-tenants` for the
containerized `api` service while host `dotnet run` keeps the `localhost`
default. Hardcoding it was this repository's documented dead end: the `api`
container started cleanly and `/health/ready` passed (the catalog is reachable
by service name), but every tenant-scoped request failed, because the seeded
row pointed at a `localhost` cluster that does not exist inside the container.
Re-seeding also *updates* changed coordinates now — returning the existing row
untouched made the previously documented "just re-seed" remedy a silent no-op.

Seeding is safe when several instances boot at once: the check-then-insert
races are caught and resolved by re-reading the winner's row rather than
crashing the host.

Every service in the dev stack binds to `127.0.0.1` by default and Redis
requires a password — it holds each tenant's database coordinates, so write
access to it means the ability to point a tenant at a database you control.

## 12. Tenant lifecycle and the operator boundary

The catalog needs a write side. Suspension documented as "run an `UPDATE`" is
not an operation, it is a foot-gun: the row changes, nothing invalidates, and
every API instance keeps serving the suspended tenant until its cache entry
expires — defeating the invalidation design in section 5 entirely.

`TenantLifecycleService` (Catalog.Admin) owns suspend, reactivate, archive,
plan change, and database/credential rotation. Each does four things as one
operation: write the row, append a `tenant_events` audit entry (the table was
modeled from the start but had no writer), invalidate the tenant's cached
metadata fleet-wide via `ITenantCacheControl`, and evict its pooled
`NpgsqlDataSource` so a repointed tenant does not keep using the old pool.
Invalidation is published *after* the commit — publishing first lets another
instance repopulate from the pre-commit row and stay stale.

`ITenantCacheControl` is always resolvable: without caching configured it binds
to a no-op, so callers never branch on whether Redis exists.

**The operator boundary.** Two surfaces act across tenants rather than within
one — `/health/tenants` (every tenant's key, status and circuit state) and
`/api/admin/tenants/*`. Both are exempt from tenant resolution, so they carry no
tenant context and cannot rely on the section 3 rejection matrix for anything.
They are gated on the `saas_operator` claim
(`MultiTenancyOptions.OperatorClaimType`) via the `SaasOperator` policy. The
dev token endpoint can mint operator tokens (`{"operator": true}`) for local
use. `/api/_diagnostics/db` discloses the physical database name and is
operator-gated outside Development for the same reason.

## 13. Fail-fast configuration and abuse resistance

- The JWT signing key in this repository is public. Outside Development the API
  **refuses to start** if `Jwt:SigningKey` is missing, equal to that dev key, or
  under 32 bytes — silently falling back meant anyone could mint a valid token
  for any tenant. `ConnectionStrings:Catalog` fails startup the same way rather
  than defaulting to a localhost/postgres database.
- Rate limiting is partitioned by tenant key when present, else by client IP:
  the HTTP-layer sibling of the connection-pool bulkhead, so one noisy tenant
  cannot consume another's request budget. It runs before authentication, so
  floods are shed before any JWT crypto or catalog lookup.
- Persistence failures map to the status codes clients can act on rather than
  500s: duplicate `TaxId`/SKU/invoice number → 409, FK-restricted delete → 409,
  lost `xmin` optimistic-concurrency race → 412. Entitlement failures
  (`FeatureNotAvailableException`, `QuotaExceededException`) map to the 403
  shape their contracts always advertised, from anywhere they are thrown.

## 14. Billing-domain correctness notes

Two implementation details in the demo domain are worth stating because both
were wrong in ways that only show up under real use:

- **Invoice numbering** comes from a Postgres sequence, not `COUNT(*)+1`.
  Counting failed twice over: two concurrent creates read the same count and
  produced the same number, and after *any* delete the count went backwards, so
  the next create deterministically collided with an existing number — a tenant
  could permanently break invoice creation by deleting a single invoice.
  Sequential per-tenant numbering stays trivial because each tenant has its own
  database, so the sequence needs no cross-tenant coordination. Numbers may have
  gaps (rolled-back transactions); duplicates are what must never happen.
- **Quota enforcement** counts the current calendar month on the *server* clock
  inside a serializable transaction. Counting by the client-supplied `IssueDate`
  let a caller backdate past the plan limit, and the plain check-then-insert let
  concurrent creates both observe `limit-1` and both commit.

In Development only, and gated by the `SeedCatalogOnStartup` configuration key
(default `true`), the API applies pending catalog migrations and seeds the
demo tenants automatically at startup, so `docker compose up` followed by
`dotnet run` requires no manual migration/seed step. This is explicitly
disabled (`SeedCatalogOnStartup=false`) in every integration test host that
substitutes a fake `ITenantStore` or does not care about the catalog, so tests
never implicitly depend on a reachable catalog database unless they mean to.
