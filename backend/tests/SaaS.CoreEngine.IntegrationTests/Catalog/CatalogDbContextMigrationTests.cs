using Catalog.Admin.Domain;
using Catalog.Admin.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Catalog;

/// <summary>
/// Acceptance: the InitialCreate migration applies cleanly against a real
/// PostgreSQL instance, the seed is idempotent, and the unique constraint on
/// tenants.db_name is actually enforced by the database (not just by convention).
/// </summary>
public sealed class CatalogDbContextMigrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("saas_catalog")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public async Task InitializeAsync() => await _container.StartAsync();

    public async Task DisposeAsync() => await _container.DisposeAsync();

    private CatalogDbContext CreateContext()
    {
        var options = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(_container.GetConnectionString())
            .Options;
        return new CatalogDbContext(options);
    }

    [Fact]
    public async Task Migration_Applies_Cleanly_On_A_Fresh_Database()
    {
        await using var db = CreateContext();

        await db.Database.MigrateAsync();

        var appliedMigrations = await db.Database.GetAppliedMigrationsAsync();
        appliedMigrations.Should().Contain(m => m.EndsWith("InitialCreate", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Seed_Is_Idempotent_And_Produces_Expected_Plans_And_Tenants()
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync();

        await CatalogSeeder.SeedAsync(db);
        await CatalogSeeder.SeedAsync(db); // second call must not duplicate rows

        var plans = await db.Plans.ToListAsync();
        plans.Should().HaveCount(3);
        plans.Select(p => p.Code).Should().BeEquivalentTo("starter", "pro", "enterprise");

        var tenants = await db.Tenants.Include(t => t.Plan).ToListAsync();
        tenants.Should().HaveCount(2);

        var acme = tenants.Single(t => t.Key == "acme");
        acme.Plan.Code.Should().Be("starter");
        acme.Status.Should().Be(TenantStatus.Active);

        var globex = tenants.Single(t => t.Key == "globex");
        globex.Plan.Code.Should().Be("pro");
    }

    [Fact]
    public async Task Duplicate_DbName_Across_Tenants_Violates_The_Unique_Constraint()
    {
        await using var db = CreateContext();
        await db.Database.MigrateAsync();
        await CatalogSeeder.SeedAsync(db);

        var starter = await db.Plans.SingleAsync(p => p.Code == "starter");
        var now = DateTimeOffset.UtcNow;

        db.Tenants.Add(new Tenant
        {
            Id = Guid.NewGuid(),
            Key = "duplicate-db-tenant",
            Name = "Duplicate DB Tenant",
            PlanId = starter.Id,
            Status = TenantStatus.Active,
            DbHost = "localhost",
            DbPort = 5434,
            DbName = "tenant_acme", // collides with the seeded "acme" tenant
            CredentialRef = "tenants-cluster",
            CreatedAt = now,
            UpdatedAt = now,
        });

        var act = async () => await db.SaveChangesAsync();

        await act.Should().ThrowAsync<DbUpdateException>();
    }
}
