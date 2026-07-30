using BuildingBlocks.MultiTenancy;
using Catalog.Admin.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace SaaS.CoreEngine.IntegrationTests.Tenancy;

/// <summary>
/// WebApplicationFactory that replaces the real catalog-backed ITenantStore (and
/// removes the CatalogDbContext registration that would otherwise try to connect
/// to a real Postgres instance) with an in-memory FakeTenantStore seeded with
/// known tenants, so the middleware pipeline can be exercised without Docker.
/// </summary>
internal sealed class TenantResolutionTestFactory : WebApplicationFactory<Program>
{
    public FakeTenantStore TenantStore { get; } = new FakeTenantStore()
        .Add(FakeTenantStore.CreateSample("acme"))
        .Add(FakeTenantStore.CreateSample("globex"))
        .Add(FakeTenantStore.CreateSample("suspended-co", TenantStatus.Suspended));

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Disables the Program.cs startup seeder - this factory intentionally
        // removes CatalogDbContext below, so there is no catalog database for
        // it to migrate/seed against.
        builder.UseSetting("SeedCatalogOnStartup", "false");

        builder.ConfigureServices(services =>
        {
            services.RemoveAll<CatalogDbContext>();
            services.RemoveAll<DbContextOptions<CatalogDbContext>>();
            services.RemoveAll<ITenantStore>();
            services.AddSingleton<ITenantStore>(TenantStore);
        });
    }
}
