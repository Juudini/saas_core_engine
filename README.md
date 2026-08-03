# SaaS Multi-Tenant Isolation Engine

A Database-per-Tenant multi-tenancy building block for .NET 10: dynamic
per-tenant connection resolution, JWT authentication with tenant-claim
cross-checking, a three-layer tenant metadata cache, plan-based feature
flags/quotas, per-tenant resilience (timeout + circuit breaker), and a
migration tool with per-tenant failure isolation.

See [`docs/SDD.md`](docs/SDD.md) for the full design rationale.

## Solution layout

```
src/BuildingBlocks/BuildingBlocks.MultiTenancy/   Reusable multi-tenancy plumbing (no DB dependency)
src/Services/Catalog.Admin/                       Central catalog: Plan/Tenant/PlanFeature/PlanQuota + EF store
src/Services/SaaS.CoreEngine.Api/                 The tenant-facing API (billing domain demo: Customer/Product/Invoice)
src/Tools/Tools.DbMigrator/                        Sweeps active tenants and applies pending migrations
tests/BuildingBlocks.MultiTenancy.UnitTests/       Pure unit tests, no Docker required
tests/SaaS.CoreEngine.IntegrationTests/            Testcontainers-backed integration tests (require Docker)
docker/postgres-tenants/init/                      First-boot script creating the demo tenant databases
docker-compose.yml                                 Local dev stack: postgres-central, postgres-tenants, redis, api
```

## Prerequisites

- .NET SDK 10.0+
- Docker Desktop (for `docker compose` and for the Testcontainers-backed
  integration tests)
- `dotnet-ef` global tool (`dotnet tool install --global dotnet-ef`), matching
  the EF Core version pinned in `Directory.Packages.props`

## Cold start

Runs the API and `Tools.DbMigrator` on the host via `dotnet run`, with Postgres
and Redis provided by docker-compose. To run the API in compose instead, see
"Running the whole stack in compose" below.

```powershell
# 1. Copy the environment template (edit if you need non-default ports/credentials)
Copy-Item .env.example .env

# 2. Start Postgres (catalog + tenants cluster) and Redis
docker compose up -d postgres-central postgres-tenants redis

# 3. Wait for all three to report healthy
docker compose ps

# 4. Apply the catalog migration
$env:DOTNET_CATALOG_CONNECTION = "Host=localhost;Port=5433;Database=saas_catalog;Username=postgres;Password=postgres"
dotnet ef database update --project src/Services/Catalog.Admin/Catalog.Admin.csproj --context CatalogDbContext

# 5. Run the API once - in Development, it automatically seeds two demo
#    tenants (acme -> Starter plan, globex -> Pro plan) on startup.
dotnet run --project src/Services/SaaS.CoreEngine.Api/SaaS.CoreEngine.Api.csproj
# (Ctrl+C once you see "Application started" - the seed has already run)

# 6. Apply the billing schema to both tenant databases
$env:ConnectionStrings__Catalog = "Host=localhost;Port=5433;Database=saas_catalog;Username=postgres;Password=postgres"
dotnet run --project src/Tools/Tools.DbMigrator/Tools.DbMigrator.csproj
# Expected output: "acme: Applied (...)" and "globex: Applied (...)"

# 7. Run the API again and try it
dotnet run --project src/Services/SaaS.CoreEngine.Api/SaaS.CoreEngine.Api.csproj
```

Get a dev JWT and call the API (Development-only `/api/dev/token` endpoint).
The API listens on **5147** (`Properties/launchSettings.json`):

```powershell
$token = (Invoke-RestMethod -Method Post -Uri http://localhost:5147/api/dev/token `
    -ContentType "application/json" -Body '{"tenantKey":"acme"}').accessToken

Invoke-RestMethod -Uri http://localhost:5147/api/_diagnostics/whoami `
    -Headers @{ Authorization = "Bearer $token"; "X-Tenant-Id" = "acme" }

Invoke-RestMethod -Uri http://localhost:5147/api/_diagnostics/db `
    -Headers @{ Authorization = "Bearer $token"; "X-Tenant-Id" = "acme" }
# currentDatabase should be "tenant_acme". Repeat with tenantKey "globex" and
# X-Tenant-Id "globex" - currentDatabase will be "tenant_globex".
```

Operator-only surfaces (`/health/tenants`, `/api/admin/tenants/*`) need a token
carrying the operator claim:

```powershell
$opToken = (Invoke-RestMethod -Method Post -Uri http://localhost:5147/api/dev/token `
    -ContentType "application/json" -Body '{"tenantKey":"acme","operator":true}').accessToken

Invoke-RestMethod -Uri http://localhost:5147/health/tenants `
    -Headers @{ Authorization = "Bearer $opToken" }
```

`src/Services/SaaS.CoreEngine.Api/SaaS.CoreEngine.Api.http` has the same calls
plus the business endpoints, ready to run from an IDE.

### Enabling the Redis-backed tenant cache locally

By default, `dotnet run` on the host does not set `Redis:ConnectionString`,
so `ITenantStore` resolves directly against the catalog (correct, just
uncached). To exercise the three-layer cache locally against the Redis
container started above:

```powershell
$env:Redis__ConnectionString = "localhost:6379,password=devredispassword"
dotnet run --project src/Services/SaaS.CoreEngine.Api/SaaS.CoreEngine.Api.csproj
```

Redis is password-protected even locally because the L2 cache holds each
tenant's database coordinates: whoever can write to it can point a tenant at a
database they control.

### Running the whole stack in compose

```powershell
docker compose up -d
```

The `api` service seeds the demo tenants with `DbHost=postgres-tenants`
(`CatalogSeed__TenantDbHost`), so it reaches the tenants cluster by service
name. If you previously seeded from the host, the seeder updates the existing
rows' coordinates rather than leaving them stale — meaning the two modes
overwrite each other's host values. Pick one per catalog database, or run
`Tools.DbMigrator` and the API from the same side.

## Running the tests

```powershell
# Unit tests only (no Docker required)
dotnet test tests/BuildingBlocks.MultiTenancy.UnitTests

# Full suite, including Testcontainers-backed integration tests (Docker required)
dotnet test SaaS.CoreEngine.slnx
```

`TenantDbContextResolutionTests` additionally expects the docker-compose
Postgres stack to be up (it resolves against the published 5434 port rather
than starting its own container).

## Operations

### Add a new tenant

There is no self-service provisioning UI - this is a deliberate, auditable
operation:

1. Create the physical database on the tenants cluster:
   ```sql
   CREATE DATABASE tenant_<key>;
   \c tenant_<key>
   CREATE EXTENSION IF NOT EXISTS citext;
   ```
2. Insert a row into the catalog's `tenants` table with `Key`, `Name`,
   `PlanId`, `DbHost`, `DbPort`, `DbName`, `CredentialRef`, `Status='Active'`,
   `CreatedAt`, `UpdatedAt`. Three constraints are enforced at runtime and
   will otherwise fail the first request for that tenant:
   - `Key` must match `MultiTenancy:TenantKeyPattern` (default
     `^[a-z0-9][a-z0-9_-]{0,63}$`).
   - `DbHost` must appear in `TenantCredentials:AllowedHosts`.
   - `DbName` must match `TenantCredentials:DatabaseNamePattern` (default
     `^[a-z0-9_]{1,63}$`).
   - `CredentialRef` must match an entry under
     `TenantCredentials:Credentials` - never store a raw password on the row.
3. Apply the billing schema:
   ```powershell
   dotnet run --project src/Tools/Tools.DbMigrator/Tools.DbMigrator.csproj -- --tenant <key>
   ```
   Preview first with `--dry-run --tenant <key>`. An unknown key exits `1`, an
   unrecognized switch exits `2`, and any tenant failure exits `1`.

### Suspend, reactivate, change plan, rotate credentials

Use the operator API, not raw SQL. Each call writes the catalog row, appends a
`tenant_events` audit entry, invalidates the tenant's cached metadata across
every API instance, and drops its pooled connections. A manual `UPDATE` does
none of that, so the fleet keeps serving the old state until the cache expires.

```powershell
$h = @{ Authorization = "Bearer $opToken" }
Invoke-RestMethod -Method Post -Uri http://localhost:5147/api/admin/tenants/acme/suspend `
    -Headers $h -ContentType "application/json" -Body '{"reason":"non-payment"}'
Invoke-RestMethod -Method Post -Uri http://localhost:5147/api/admin/tenants/acme/reactivate -Headers $h
Invoke-RestMethod -Method Post -Uri http://localhost:5147/api/admin/tenants/acme/plan `
    -Headers $h -ContentType "application/json" -Body '{"planCode":"pro"}'
Invoke-RestMethod -Method Post -Uri http://localhost:5147/api/admin/tenants/acme/rotate-database `
    -Headers $h -ContentType "application/json" -Body '{"credentialRef":"tenants-cluster-2026"}'
```

Credential rotation is two steps: add the new `CredentialRef` to
`TenantCredentials:Credentials` (secret store, not appsettings), then call
`rotate-database`. The next request builds a fresh data source with the new
credentials; the old pool is disposed.

### Production checklist

- `Jwt:SigningKey` from a secret store, ≥32 bytes. The API **refuses to start**
  outside Development with no key, the committed dev key, or a short one.
- `ConnectionStrings:Catalog` set explicitly - the localhost fallback is
  Development-only and also fails startup elsewhere.
- `TenantCredentials:AllowedHosts` listing only your real tenant clusters, and
  per-cluster credentials that are **not** superuser.
- `Redis:ConnectionString` with a password; the L2 cache holds tenant database
  coordinates.
- `RateLimiting:PermitLimit` / `WindowSeconds` tuned for your traffic
  (defaults: 100 requests / 10s per tenant, else per IP).
- `AllowedHosts` narrowed from `*` to your real hostnames if you enable
  subdomain resolution.
- `SeedCatalogOnStartup` is Development-only by construction; schema changes go
  through `dotnet ef database update` and `Tools.DbMigrator` in the pipeline.

## Known limitations

- **`Tools.DbMigrator` partial-batch failures**: see `docs/SDD.md` section 10 -
  EF Core 10 does not wrap a tenant's full migration batch in one transaction,
  so a `Failed` outcome means "inspect that tenant's actual schema state", not
  "nothing was applied".
- **One catalog, one seeding mode**: the demo-tenant seeder writes whichever
  `CatalogSeed:TenantDbHost` the running process is configured with, so
  alternating between host `dotnet run` and the compose `api` service against
  the same catalog rewrites those rows each time.
- **No cross-region/multi-cluster routing**: a tenant has exactly one
  `(host, port, database)`; there is no read-replica or failover coordinate.

## 🔗 Links

<a href="https://www.linkedin.com/in/juandebandi/"><img alt="LinkedIn" title="LinkedIn" src="https://custom-icon-badges.demolab.com/badge/-LinkedIn-231b2e?style=for-the-badge&logoColor=F8D866&logo=LinkedIn"/></a>
<a href="https://juandebandi.dev/"><img alt="Portfolio" title="Portfolio" src="https://custom-icon-badges.demolab.com/badge/-|Portfolio-1F222E?style=for-the-badge&logoColor=F8D866&logo=link-external"/></a>
<a href="mailto:juudinidev@gmail.com">
<img src="https://custom-icon-badges.demolab.com/badge/-Email-231b2e?style=for-the-badge&logoColor=F8D866&logo=gmail" alt="Email">
</a>
