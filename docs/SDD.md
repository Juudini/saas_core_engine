# Software Design Document — SaaS Multi-Tenant Isolation Engine

## 1. Purpose and scope

This document describes the design of a Database-per-Tenant multi-tenancy
building block for .NET 10 SaaS products. It is the reference for every design
decision implemented in this repository, organized by the same 11 milestones
(Hito 0 through Hito 10) used to build it incrementally, each ending in a
verified green build/test state before the next began.

The engine provides:

- Dynamic, per-tenant database connection resolution (Database-per-Tenant, not
  a shared schema with a tenant discriminator column).
- JWT-based authentication with a `tenant_id` claim cross-checked against the
  resolved tenant, closing the "confused deputy" gap where a valid token for
  tenant A is replayed against tenant B's subdomain/header.
- Plan-based feature flags and usage quotas, enforced per request.
- Resilience per tenant (timeout + circuit breaker), so one tenant's database
  outage cannot degrade any other tenant.
- A migration tool that sweeps all active tenants and applies pending EF Core
  migrations with per-tenant failure isolation.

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

**Rejection matrix** (`TenantResolverMiddleware`):

| Condition | Status |
|---|---|
| No tenant key resolvable (no header, no subdomain) | 400 |
| Tenant key unknown to the store | 401 |
| Tenant status is Suspended/Archived | 403 |
| JWT `tenant_id` claim present but differs from resolved key | 401 |

Exempt paths (`/health`, `/openapi`, `/api/dev/token`) bypass the middleware
entirely.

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
- `ITenantDataSourceProvider` (`PooledTenantDataSourceProvider`, Singleton):
  one `NpgsqlDataSource` per tenant, cached in a `ConcurrentDictionary`. Each
  data source has its own `MaxPoolSize` (default 20via
  `MultiTenancyOptions.MaxPoolSizePerTenant`) — this is the connection-pool
  bulkhead: one tenant flooding its pool cannot starve another tenant's
  connections, because they are different pools entirely.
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
poison the cache for the correct key later).

**Invalidation**: `RedisTenantCacheInvalidator` uses Redis Pub/Sub on channel
`tenant:invalidate`. When any API instance suspends/updates a tenant, it
publishes an invalidation; every instance (including the publisher) evicts
its local L1 entry. Without this, a horizontally-scaled API fleet could keep
serving a suspended tenant from L1 on other instances for up to `L1Ttl`.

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
  tenant (`AddTimeout(3s)` + `AddCircuitBreaker`, `FailureRatio=0.5`,
  `MinimumThroughput=4`, `SamplingDuration=30s`, `BreakDuration=15s`). A
  failing tenant's database trips only *that* tenant's circuit — this is the
  resilience half of the bulkhead described in section 4; the pool bulkhead
  stops one tenant from starving another's connections, the circuit breaker
  stops one tenant's outage from blocking request threads across the fleet.
- `TenantResilienceConnectionInterceptor` wraps both connection-open and
  command execution in the tenant's pipeline, because a pooled connection can
  be already open when the underlying database goes down — the failure
  surfaces on the next command, not on `OpenAsync`.
- `/health/live`: zero checks, ever — must never depend on any database, so a
  tenant outage (or even a catalog outage) cannot flip process liveness.
- `/health/ready`: catalog reachability only. If the catalog is down, no
  tenant can be resolved at all, so this correctly gates readiness; individual
  tenant databases are deliberately *not* part of readiness (one tenant's
  outage must not take the whole fleet out of the load balancer).
- `/health/tenants`: observability only (per-tenant circuit state), never
  gates readiness or liveness.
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
- Takes a Postgres advisory lock (`pg_advisory_lock`, keyed by a hash of the
  tenant's GUID) before migrating, so two concurrent migrator runs (e.g. two
  overlapping deploys) cannot race on the same tenant database.
- `--dry-run` reports pending migrations without applying anything and without
  writing to `tenant_migration_history`.
- One tenant's migration failure (including a connection failure) is recorded
  as `Failed` in `tenant_migration_history` without aborting the sweep for
  other tenants; the process exit code is `1` if any tenant failed.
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

**Known limitation, not silently worked around**: `CatalogSeeder` hardcodes
the demo tenants' `DbHost` as `"localhost"`, which is correct when the API
runs as `dotnet run` on the host talking to compose's published ports, but
incorrect for the containerized `api` service talking to `postgres-tenants`
by Docker service name. The verified, working flow in this repository is:
compose provides Postgres + Redis, the API and `Tools.DbMigrator` run on the
host via `dotnet run`. Running the `api` service itself inside compose against
the seeded demo tenants requires either re-seeding with
`DbHost="postgres-tenants"`, or a tenant-specific host override not yet built.
See the README for the exact commands that were run and verified.

In Development only, and gated by the `SeedCatalogOnStartup` configuration key
(default `true`), the API applies pending catalog migrations and seeds the
demo tenants automatically at startup, so `docker compose up` followed by
`dotnet run` requires no manual migration/seed step. This is explicitly
disabled (`SeedCatalogOnStartup=false`) in every integration test host that
substitutes a fake `ITenantStore` or does not care about the catalog, so tests
never implicitly depend on a reachable catalog database unless they mean to.
