using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using BuildingBlocks.MultiTenancy;

namespace SaaS.CoreEngine.Api.Infrastructure;

/// <summary>
/// Enables `dotnet ef migrations add` against BillingDbContext without DI. Points
/// at a representative tenant database for design-time purposes only - the
/// connection string here is never used at runtime, where BillingDbContext is
/// always resolved per-tenant via AddTenantDbContext. Reads
/// DOTNET_TENANT_CONNECTION so no credential is hardcoded, with a local-dev
/// fallback pointing at the "acme" tenant database.
/// </summary>
public sealed class BillingDbContextFactory : IDesignTimeDbContextFactory<BillingDbContext>
{
    public BillingDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("DOTNET_TENANT_CONNECTION")
            ?? "Host=localhost;Port=5434;Database=tenant_acme;Username=postgres;Password=postgres";

        var optionsBuilder = new DbContextOptionsBuilder<BillingDbContext>();
        optionsBuilder.UseNpgsql(connectionString, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory"));

        return new BillingDbContext(optionsBuilder.Options);
    }
}
