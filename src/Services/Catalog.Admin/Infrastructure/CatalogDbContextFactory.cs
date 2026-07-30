using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Catalog.Admin.Infrastructure;

/// <summary>
/// Enables `dotnet ef migrations add` against CatalogDbContext without needing the
/// full DI container. The connection string here is design-time only (never used
/// at runtime) and is read from the DOTNET_CATALOG_CONNECTION env var so no secret
/// is hardcoded, with a local-dev fallback for convenience.
/// </summary>
public sealed class CatalogDbContextFactory : IDesignTimeDbContextFactory<CatalogDbContext>
{
    public CatalogDbContext CreateDbContext(string[] args)
    {
        var connectionString = Environment.GetEnvironmentVariable("DOTNET_CATALOG_CONNECTION")
            ?? "Host=localhost;Port=5433;Database=saas_catalog;Username=postgres;Password=postgres";

        var optionsBuilder = new DbContextOptionsBuilder<CatalogDbContext>();
        optionsBuilder.UseNpgsql(connectionString, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory"));

        return new CatalogDbContext(optionsBuilder.Options);
    }
}
