using System.Text;
using System.Threading.RateLimiting;
using BuildingBlocks.MultiTenancy;
using Catalog.Admin;
using Catalog.Admin.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.IdentityModel.Tokens;
using SaaS.CoreEngine.Api.Auth;
using SaaS.CoreEngine.Api.Infrastructure;

var builder = WebApplication.CreateBuilder(args);

// Add services to the container.

builder.Services.AddControllers();
// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

// --- Catalog (central database) ---
// The localhost/postgres fallback exists for `dotnet run` convenience only -
// outside Development a missing connection string is a deployment mistake and
// must fail the process at startup, not silently point at localhost.
var catalogConnectionString = builder.Configuration.GetConnectionString("Catalog");
if (string.IsNullOrWhiteSpace(catalogConnectionString))
{
    if (!builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "ConnectionStrings:Catalog is not configured. The development-only localhost fallback " +
            "is disabled outside the Development environment.");
    }

    catalogConnectionString = "Host=localhost;Port=5433;Database=saas_catalog;Username=postgres;Password=postgres";
}

builder.Services.AddDbContext<CatalogDbContext>(options =>
    options.UseNpgsql(catalogConnectionString, npg =>
    {
        npg.MigrationsHistoryTable("__EFMigrationsHistory");
        // The catalog is on every request's hot path (tenant resolution), so a
        // brief transient blip - a failover, a dropped connection - should be
        // retried rather than surfaced as a failed request for every tenant.
        npg.EnableRetryOnFailure(maxRetryCount: 3, maxRetryDelay: TimeSpan.FromSeconds(2), errorCodesToAdd: null);
        npg.CommandTimeout(5);
    }));
builder.Services.AddScoped<ITenantStore, EfCoreTenantStore>();
builder.Services.AddScoped<TenantLifecycleService>();

// --- Multi-tenancy building blocks ---
builder.Services.AddMultiTenancy(builder.Configuration);

// --- Three-layer tenant cache  ---
// Wired only when Redis__ConnectionString is configured (the docker-compose
// stack sets it to "redis:6379"). Without it, ITenantStore resolves directly
// against the catalog on every request - still correct, just without the L1/L2
// cache described in the SDD. This keeps `dotnet run` usable without Docker.
var redisConnectionString = builder.Configuration["Redis:ConnectionString"];
if (!string.IsNullOrWhiteSpace(redisConnectionString))
{
    builder.Services.AddMemoryCache();
    builder.Services.AddSingleton<StackExchange.Redis.IConnectionMultiplexer>(_ =>
        StackExchange.Redis.ConnectionMultiplexer.Connect(redisConnectionString));
    builder.Services.AddStackExchangeRedisCache(options =>
    {
        options.Configuration = redisConnectionString;
        options.InstanceName = "saas-tenant-cache:";
    });
    builder.Services.AddSingleton<ITenantCacheInvalidator, RedisTenantCacheInvalidator>();
    builder.Services.AddTenantCaching();
}

// --- Dynamic per-tenant DbContext ---
// Registers BillingDbContext (which extends TenantDbContext with the billing
// domain entities) rather than the base TenantDbContext directly,
// since that is the concrete type the controllers depend on. Resolves its
// connection from ICurrentTenantContext.Tenant at construction time via a pooled
// NpgsqlDataSource per tenant (bulkhead: MaxPoolSizePerTenant).
builder.Services.AddTenantDbContext<BillingDbContext>(builder.Configuration);

// --- JWT authentication ---
builder.Services.Configure<JwtOptions>(builder.Configuration.GetSection(JwtOptions.SectionName));
var jwtSection = builder.Configuration.GetSection(JwtOptions.SectionName);
var jwtIssuer = jwtSection["Issuer"] ?? "saas-core-engine";
var jwtAudience = jwtSection["Audience"] ?? "saas-core-engine-clients";

// The dev key is publicly known (it is committed to this repository), so it can
// never be allowed to validate tokens outside Development: anyone could mint a
// token for any tenant. Missing, dev-default, or too-short keys fail startup.
const string devOnlySigningKey = "dev-only-signing-key-not-for-production-use-minimum-32-bytes!!";
var jwtSigningKey = jwtSection["SigningKey"];
if (string.IsNullOrWhiteSpace(jwtSigningKey))
{
    if (!builder.Environment.IsDevelopment())
    {
        throw new InvalidOperationException(
            "Jwt:SigningKey is not configured. The committed development key is disabled outside " +
            "the Development environment - configure a secret key of at least 32 bytes.");
    }

    jwtSigningKey = devOnlySigningKey;
}
else if (!builder.Environment.IsDevelopment())
{
    if (jwtSigningKey == devOnlySigningKey)
    {
        throw new InvalidOperationException(
            "Jwt:SigningKey is set to the publicly known development key. Configure a real secret " +
            "outside the Development environment.");
    }

    if (Encoding.UTF8.GetByteCount(jwtSigningKey) < 32)
    {
        throw new InvalidOperationException(
            "Jwt:SigningKey must be at least 32 bytes for HMAC-SHA256.");
    }
}

builder.Services
    .AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtIssuer,
            ValidateAudience = true,
            ValidAudience = jwtAudience,
            ValidateLifetime = true,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtSigningKey)),
            ClockSkew = TimeSpan.FromSeconds(30),
        };
    });

// The reserved operator claim (MultiTenancyOptions.OperatorClaimType) gates
// operator-facing surfaces like /health/tenants, which enumerate data across
// tenants and must never be readable with a plain tenant token - or anonymously.
var operatorClaimType = builder.Configuration
    .GetSection(MultiTenancyOptions.SectionName)["OperatorClaimType"] ?? "saas_operator";
builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(AuthorizationPolicies.SaasOperator,
        policy => policy.RequireAuthenticatedUser().RequireClaim(operatorClaimType));
});

// --- Per-partition rate limiting ---
// Partitioned by tenant key when present (one noisy tenant cannot consume
// another tenant's request budget - the HTTP-layer sibling of the connection
// pool bulkhead), by remote IP otherwise. Runs before authentication so floods
// are shed before any JWT crypto or catalog work.
var rateLimitSection = builder.Configuration.GetSection("RateLimiting");
var rateLimitPermits = rateLimitSection.GetValue("PermitLimit", 100);
var rateLimitWindowSeconds = rateLimitSection.GetValue("WindowSeconds", 10);
var tenantHeaderName = builder.Configuration
    .GetSection(MultiTenancyOptions.SectionName)["HeaderName"] ?? "X-Tenant-Id";
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    options.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(context =>
    {
        var tenantKey = context.Request.Headers[tenantHeaderName].ToString();
        var partitionKey = string.IsNullOrWhiteSpace(tenantKey)
            ? $"ip:{context.Connection.RemoteIpAddress}"
            : $"tenant:{tenantKey.Trim().ToLowerInvariant()}";

        return RateLimitPartition.GetFixedWindowLimiter(partitionKey, _ => new FixedWindowRateLimiterOptions
        {
            PermitLimit = rateLimitPermits,
            Window = TimeSpan.FromSeconds(rateLimitWindowSeconds),
            QueueLimit = 0,
        });
    });
});

// --- Resilience and observability ---
// Order matters: the tenant-availability handler runs first so a real database
// outage maps to 503 before the persistence handler considers it.
builder.Services.AddExceptionHandler<TenantUnavailableExceptionHandler>();
builder.Services.AddExceptionHandler<PlanEntitlementExceptionHandler>();
builder.Services.AddExceptionHandler<PersistenceExceptionHandler>();
builder.Services.AddProblemDetails();
builder.Services.AddSingleton(TimeProvider.System);

// /health/live: process is up, no dependency checks - a tenant DB outage must
// never affect this, so it stays intentionally empty of DB checks.
// /health/ready: catalog reachable - if the catalog is down, no tenant can be
// resolved at all, so THIS (unlike per-tenant DBs) correctly gates readiness.
builder.Services.AddHealthChecks()
    .AddCheck<CatalogHealthCheck>("catalog", tags: ["ready"]);

var app = builder.Build();

// Development-only cold-start convenience: applies pending catalog migrations
// and seeds the two demo tenants (acme/globex) so a fresh `docker compose up`
// is immediately usable without a manual migration/seed step. Never runs
// outside Development - production catalog schema changes go through a
// deliberate, reviewed migration step, not an implicit one on process start.
// Gated additionally by "SeedCatalogOnStartup" (default true) so integration
// test WebApplicationFactory hosts that intentionally remove CatalogDbContext
// (e.g. TenantResolutionTestFactory's fake-store tests) can opt out via
// config instead of unconditionally requiring a real catalog database.
if (app.Environment.IsDevelopment() && app.Configuration.GetValue("SeedCatalogOnStartup", true))
{
    using var scope = app.Services.CreateScope();
    var catalogDb = scope.ServiceProvider.GetRequiredService<CatalogDbContext>();
    await catalogDb.Database.MigrateAsync();

    // The demo tenants' database host must match how THIS process reaches the
    // tenants cluster: "localhost" for `dotnet run` against compose's published
    // ports, "postgres-tenants" for the containerized api service. Compose sets
    // CatalogSeed__TenantDbHost accordingly - see SDD section 11.
    await CatalogSeeder.SeedAsync(
        catalogDb,
        app.Configuration.GetValue("CatalogSeed:TenantDbHost", CatalogSeeder.DefaultTenantDbHost)!,
        app.Configuration.GetValue("CatalogSeed:TenantDbPort", CatalogSeeder.DefaultTenantDbPort));
}

app.UseExceptionHandler();

// Order is normative - see SDD section 3:
//   UseAuthentication() populates HttpContext.User BEFORE UseTenantResolution()
//   reads the tenant_id claim for the header/claim cross-check. Reversing this
//   order would make the claim check silently always pass.
if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.UseHttpsRedirection();

app.UseRateLimiter();

app.UseAuthentication();
app.UseTenantResolution();
app.UseAuthorization();

// Enriches every log line for the duration of the request with the active
// tenant's key, so logs from different tenants can be filtered/correlated -
// see SDD section 8. Placed after UseTenantResolution() so the tenant is
// already on ICurrentTenantContext by the time this runs.
app.Use(async (context, next) =>
{
    var tenantContext = context.RequestServices.GetRequiredService<ICurrentTenantContext>();
    if (tenantContext.TryGet(out var tenant))
    {
        using (app.Logger.BeginScope(new Dictionary<string, object> { ["TenantKey"] = tenant.Key }))
        {
            await next(context);
        }
    }
    else
    {
        await next(context);
    }
});

app.MapControllers();

app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = _ => false, // no checks at all - process liveness only
});

app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready"),
});

// Dev-only JWT issuance for exercising the tenant claim cross-check without a
// real IdP. Gated on IHostEnvironment so it is unreachable outside Development -
// see SDD section 8 (risks) and DevTokenEndpointAvailabilityTests.
if (app.Environment.IsDevelopment())
{
    app.MapPost("/api/dev/token", DevTokenEndpoint.Issue);
}

app.Run();

// Exposes the top-level Program for WebApplicationFactory<Program> in integration tests.
public partial class Program
{
}
