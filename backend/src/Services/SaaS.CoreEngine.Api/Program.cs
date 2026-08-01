using System.Text;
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
var catalogConnectionString = builder.Configuration.GetConnectionString("Catalog")
    ?? "Host=localhost;Port=5433;Database=saas_catalog;Username=postgres;Password=postgres";
builder.Services.AddDbContext<CatalogDbContext>(options =>
    options.UseNpgsql(catalogConnectionString, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory")));
builder.Services.AddScoped<ITenantStore, EfCoreTenantStore>();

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
var jwtSigningKey = jwtSection["SigningKey"]
    ?? "dev-only-signing-key-not-for-production-use-minimum-32-bytes!!";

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

builder.Services.AddAuthorization();

// --- Resilience and observability ---
builder.Services.AddExceptionHandler<TenantUnavailableExceptionHandler>();
builder.Services.AddProblemDetails();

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
    await CatalogSeeder.SeedAsync(catalogDb);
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
