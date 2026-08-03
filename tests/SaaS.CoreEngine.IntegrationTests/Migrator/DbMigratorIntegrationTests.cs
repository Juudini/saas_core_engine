using System.Diagnostics;
using Catalog.Admin.Domain;
using Catalog.Admin.Infrastructure;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Testcontainers.PostgreSql;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Migrator;

/// <summary>
/// Acceptance: runs the actual Tools.DbMigrator executable (not a
/// simulation) against a real catalog seeded with 3 tenants, one of which
/// points at an unreachable database. Confirms 2 tenants migrate successfully,
/// the unreachable one is recorded as Failed in tenant_migration_history, and
/// the process exits with a non-zero code - the signal a CI/deploy pipeline
/// would use to fail the step.
/// </summary>
public sealed class DbMigratorIntegrationTests : IAsyncLifetime
{
    private readonly PostgreSqlContainer _catalogContainer = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("saas_catalog")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly PostgreSqlContainer _tenantAContainer = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("tenant_a")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private readonly PostgreSqlContainer _tenantBContainer = new PostgreSqlBuilder()
        .WithImage("postgres:18-alpine")
        .WithDatabase("tenant_b")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    private Tenant _tenantA = null!;
    private Tenant _tenantB = null!;
    private Tenant _tenantUnreachable = null!;

    public async Task InitializeAsync()
    {
        await Task.WhenAll(
            _catalogContainer.StartAsync(),
            _tenantAContainer.StartAsync(),
            _tenantBContainer.StartAsync());

        var catalogOptions = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(_catalogContainer.GetConnectionString())
            .Options;

        await using var catalogDb = new CatalogDbContext(catalogOptions);
        await catalogDb.Database.MigrateAsync();

        var plan = new Plan { Code = "starter", Name = "Starter", MonthlyPrice = 0m, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        catalogDb.Plans.Add(plan);
        await catalogDb.SaveChangesAsync();

        var aBuilder = new Npgsql.NpgsqlConnectionStringBuilder(_tenantAContainer.GetConnectionString());
        var bBuilder = new Npgsql.NpgsqlConnectionStringBuilder(_tenantBContainer.GetConnectionString());

        var now = DateTimeOffset.UtcNow;

        _tenantA = new Tenant
        {
            Id = Guid.NewGuid(), Key = "tenant-a", Name = "Tenant A", PlanId = plan.Id, Status = TenantStatus.Active,
            DbHost = aBuilder.Host!, DbPort = aBuilder.Port, DbName = aBuilder.Database!, CredentialRef = "test",
            CreatedAt = now, UpdatedAt = now,
        };
        _tenantB = new Tenant
        {
            Id = Guid.NewGuid(), Key = "tenant-b", Name = "Tenant B", PlanId = plan.Id, Status = TenantStatus.Active,
            DbHost = bBuilder.Host!, DbPort = bBuilder.Port, DbName = bBuilder.Database!, CredentialRef = "test",
            CreatedAt = now, UpdatedAt = now,
        };
        // Deliberately unreachable: a port nothing listens on.
        _tenantUnreachable = new Tenant
        {
            Id = Guid.NewGuid(), Key = "tenant-unreachable", Name = "Tenant Unreachable", PlanId = plan.Id, Status = TenantStatus.Active,
            DbHost = "127.0.0.1", DbPort = 1, DbName = "tenant_unreachable", CredentialRef = "test",
            CreatedAt = now, UpdatedAt = now,
        };

        catalogDb.Tenants.AddRange(_tenantA, _tenantB, _tenantUnreachable);
        await catalogDb.SaveChangesAsync();
    }

    public async Task DisposeAsync()
    {
        await _catalogContainer.DisposeAsync();
        await _tenantAContainer.DisposeAsync();
        await _tenantBContainer.DisposeAsync();
    }

    private static string FindMigratorAssembly()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "SaaS.CoreEngine.slnx")))
        {
            directory = directory.Parent;
        }

        if (directory is null)
        {
            throw new InvalidOperationException("Could not locate solution root to find Tools.DbMigrator build output.");
        }

        var dllPath = Path.Combine(directory.FullName, "src", "Tools", "Tools.DbMigrator", "bin", "Debug", "net10.0", "Tools.DbMigrator.dll");
        if (!File.Exists(dllPath))
        {
            throw new FileNotFoundException($"Tools.DbMigrator.dll not found at '{dllPath}' - build the solution first.");
        }

        return dllPath;
    }

    private Task<(int ExitCode, string StdOut)> RunMigratorAsync(params string[] extraArgs) =>
        RunMigratorAsync(allowedHosts: null, extraArgs);

    private async Task<(int ExitCode, string StdOut)> RunMigratorAsync(string[]? allowedHosts, params string[] extraArgs)
    {
        var dllPath = FindMigratorAssembly();
        var startInfo = new ProcessStartInfo("dotnet", [dllPath, ..extraArgs])
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.Environment["ConnectionStrings__Catalog"] = _catalogContainer.GetConnectionString();

        // The migrator resolves tenant credentials through the same
        // TenantCredentials configuration the API uses (host allowlist +
        // CredentialRef), so the test host supplies them the same way a
        // deployment would - no username/password switches exist any more.
        startInfo.Environment["TenantCredentials__Credentials__test__Username"] = "postgres";
        startInfo.Environment["TenantCredentials__Credentials__test__Password"] = "postgres";

        var hosts = allowedHosts ?? ["localhost", "127.0.0.1"];
        for (var i = 0; i < hosts.Length; i++)
        {
            startInfo.Environment[$"TenantCredentials__AllowedHosts__{i}"] = hosts[i];
        }

        using var process = Process.Start(startInfo)!;
        var stdOutTask = process.StandardOutput.ReadToEndAsync();
        var stdErrTask = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();

        var stdOut = await stdOutTask;
        var stdErr = await stdErrTask;
        return (process.ExitCode, stdOut + stdErr);
    }

    [Fact]
    public async Task Migrating_Three_Tenants_With_One_Unreachable_Migrates_Two_And_Fails_One_With_Nonzero_Exit_Code()
    {
        var (exitCode, output) = await RunMigratorAsync();

        exitCode.Should().Be(1, $"one tenant is unreachable and the process must signal failure to CI/deploy pipelines. Output:\n{output}");
        output.Should().Contain("tenant-a: Applied");
        output.Should().Contain("tenant-b: Applied");
        output.Should().Contain("tenant-unreachable: Failed");

        var catalogOptions = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(_catalogContainer.GetConnectionString())
            .Options;
        await using var catalogDb = new CatalogDbContext(catalogOptions);

        var history = await catalogDb.TenantMigrationHistories.ToListAsync();
        history.Should().HaveCount(3);
        history.Single(h => h.TenantId == _tenantA.Id).Outcome.Should().Be(MigrationOutcome.Applied);
        history.Single(h => h.TenantId == _tenantB.Id).Outcome.Should().Be(MigrationOutcome.Applied);
        history.Single(h => h.TenantId == _tenantUnreachable.Id).Outcome.Should().Be(MigrationOutcome.Failed);
    }

    [Fact]
    public async Task Dry_Run_Reports_Pending_Migrations_Without_Writing_History_Or_Applying_Anything()
    {
        var (exitCode, output) = await RunMigratorAsync("--dry-run", "--tenant", "tenant-a");

        exitCode.Should().Be(0);
        output.Should().Contain("[DRY RUN]");
        output.Should().Contain("tenant-a: Skipped");

        var catalogOptions = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(_catalogContainer.GetConnectionString())
            .Options;
        await using var catalogDb = new CatalogDbContext(catalogOptions);
        var history = await catalogDb.TenantMigrationHistories.ToListAsync();
        history.Should().BeEmpty("dry-run must never write to tenant_migration_history");

        var tenantAOptions = new DbContextOptionsBuilder<SaaS.CoreEngine.Api.Infrastructure.BillingDbContext>()
            .UseNpgsql(_tenantAContainer.GetConnectionString())
            .Options;
        await using var tenantADb = new SaaS.CoreEngine.Api.Infrastructure.BillingDbContext(tenantAOptions);
        var applied = await tenantADb.Database.GetAppliedMigrationsAsync();
        applied.Should().BeEmpty("dry-run must never actually apply migrations");
    }

    [Fact]
    public async Task Single_Tenant_Filter_Only_Processes_The_Named_Tenant()
    {
        var (exitCode, output) = await RunMigratorAsync("--tenant", "tenant-a");

        exitCode.Should().Be(0);
        output.Should().Contain("tenant-a: Applied");
        output.Should().NotContain("tenant-b:");
        output.Should().NotContain("tenant-unreachable:");
    }

    [Fact]
    public async Task Unknown_Tenant_Filter_Exits_Nonzero()
    {
        // A deploy step that asks for one specific tenant and migrates nothing
        // must not report success - it used to exit 0 and go green.
        var (exitCode, output) = await RunMigratorAsync("--tenant", "no-such-tenant");

        exitCode.Should().Be(1, $"Output:\n{output}");
        output.Should().Contain("No active tenant found");
    }

    [Fact]
    public async Task Unknown_Option_Is_Rejected_Instead_Of_Silently_Migrating_Everything()
    {
        // "--dry-runn" used to be ignored, performing a REAL migration of every
        // tenant while the operator believed they were doing a dry run.
        var (exitCode, output) = await RunMigratorAsync("--dry-runn");

        exitCode.Should().Be(2, $"Output:\n{output}");
        output.Should().Contain("Unknown option");

        var catalogOptions = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(_catalogContainer.GetConnectionString())
            .Options;
        await using var catalogDb = new CatalogDbContext(catalogOptions);
        (await catalogDb.TenantMigrationHistories.AnyAsync())
            .Should().BeFalse("a rejected command line must not touch any tenant database");
    }

    [Fact]
    public async Task Host_Outside_The_Allowlist_Is_Refused_Rather_Than_Connected_To()
    {
        // The migrator resolves credentials through the same allowlist the API
        // enforces; it previously built connection strings straight from catalog
        // rows, so a tampered row could point it at any host.
        var (exitCode, output) = await RunMigratorAsync(["example.invalid"], "--tenant", "tenant-a");

        exitCode.Should().Be(1, $"Output:\n{output}");
        output.Should().Contain("allowlist");
    }

    [Fact]
    public async Task Applied_Migration_Records_The_Schema_Version_On_The_Tenant_Row()
    {
        var (exitCode, output) = await RunMigratorAsync("--tenant", "tenant-a");
        exitCode.Should().Be(0, $"Output:\n{output}");

        var catalogOptions = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(_catalogContainer.GetConnectionString())
            .Options;
        await using var catalogDb = new CatalogDbContext(catalogOptions);

        var tenant = await catalogDb.Tenants.SingleAsync(t => t.Id == _tenantA.Id);
        tenant.SchemaVersion.Should().NotBeNullOrWhiteSpace(
            "the catalog must be able to answer what schema each tenant is on without connecting to it");
    }
}
