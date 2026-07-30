using System.Collections.Concurrent;
using System.Diagnostics;
using Catalog.Admin.Domain;
using Catalog.Admin.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Npgsql;
using SaaS.CoreEngine.Api.Infrastructure;

namespace Tools.DbMigrator;

/// <summary>
/// Console tool that connects to the central catalog, retrieves all active
/// tenants, and applies pending EF Core migrations to each tenant's database -
/// either in parallel (bounded) or sequentially, continuing past individual
/// failures and recording the outcome of every attempt in
/// tenant_migration_history so "which tenants were left half-migrated?" always
/// has an answer.
///
/// IMPORTANT (EF Core 10 breaking change from EF9): migrations are no longer
/// wrapped in a single transaction across the whole batch by default (see
/// https://learn.microsoft.com/en-us/ef/core/what-is-new/ef-core-10.0/whatsnew,
/// "Stop spanning all migrations with a single transaction"). This means a
/// multi-migration run against ONE tenant can leave that tenant's schema
/// partially migrated if a later migration in the batch fails, even though
/// each individual migration is still atomic. This tool's per-tenant failure
/// isolation (catch, log, continue to the next tenant) does not protect
/// against that intra-tenant partial-migration case - only against one
/// tenant's failure affecting others. Operators should treat a "Failed"
/// outcome as "verify this tenant's actual schema state before retrying",
/// not "nothing was applied".
/// </summary>
internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        var options = MigratorOptions.Parse(args);

        var configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args)
            .Build();

        var catalogConnectionString = configuration.GetConnectionString("Catalog")
            ?? Environment.GetEnvironmentVariable("DOTNET_CATALOG_CONNECTION")
            ?? "Host=localhost;Port=5433;Database=saas_catalog;Username=postgres;Password=postgres";

        var catalogOptions = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(catalogConnectionString)
            .Options;

        List<Tenant> tenants;
        await using (var catalogDb = new CatalogDbContext(catalogOptions))
        {
            var query = catalogDb.Tenants.Include(t => t.Plan).Where(t => t.Status == TenantStatus.Active);
            if (!string.IsNullOrWhiteSpace(options.TenantKey))
            {
                query = query.Where(t => t.Key == options.TenantKey);
            }

            tenants = await query.ToListAsync();
        }

        if (tenants.Count == 0)
        {
            Console.WriteLine(options.TenantKey is not null
                ? $"No active tenant found with key '{options.TenantKey}'."
                : "No active tenants found in the catalog.");
            return 0;
        }

        Console.WriteLine($"{(options.DryRun ? "[DRY RUN] " : "")}Processing {tenants.Count} active tenant(s) with parallelism={options.Parallelism}...");

        var results = new ConcurrentBag<TenantMigrationResult>();

        await Parallel.ForEachAsync(
            tenants,
            new ParallelOptions { MaxDegreeOfParallelism = options.Parallelism },
            async (tenant, cancellationToken) =>
            {
                var result = await MigrateTenantAsync(tenant, options, cancellationToken);
                results.Add(result);
            });

        await using (var catalogDb = new CatalogDbContext(catalogOptions))
        {
            foreach (var result in results)
            {
                if (options.DryRun)
                {
                    continue; // dry-run never writes to tenant_migration_history
                }

                catalogDb.TenantMigrationHistories.Add(new TenantMigrationHistory
                {
                    TenantId = result.TenantId,
                    MigrationId = result.MigrationSummary,
                    Outcome = result.Outcome,
                    DurationMs = result.DurationMs,
                    ErrorMessage = result.ErrorMessage,
                    AppliedAt = DateTimeOffset.UtcNow,
                });
            }

            await catalogDb.SaveChangesAsync();
        }

        var failures = results.Where(r => r.Outcome == MigrationOutcome.Failed).ToList();

        Console.WriteLine();
        Console.WriteLine("Summary:");
        foreach (var result in results.OrderBy(r => r.TenantKey))
        {
            Console.WriteLine($"  {result.TenantKey}: {result.Outcome} ({result.DurationMs} ms) {result.MigrationSummary}");
        }

        if (failures.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"{failures.Count} tenant(s) failed to migrate:");
            foreach (var failure in failures)
            {
                Console.WriteLine($"  {failure.TenantKey}: {failure.ErrorMessage}");
            }
            return 1;
        }

        return 0;
    }

    private static async Task<TenantMigrationResult> MigrateTenantAsync(
        Tenant tenant,
        MigratorOptions options,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        NpgsqlConnection? lockConnection = null;

        try
        {
            var connectionString = BuildTenantConnectionString(tenant, options);

            var dbOptions = new DbContextOptionsBuilder<BillingDbContext>()
                .UseNpgsql(connectionString, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory"))
                .Options;

            await using var db = new BillingDbContext(dbOptions);

            // pg_advisory_lock keyed by a stable hash of the tenant id prevents
            // two concurrent instances of this tool (e.g. two deploys racing)
            // from migrating the same tenant database at once. The lock is held
            // on a dedicated connection for the duration of the migration and
            // released explicitly (or implicitly on connection close).
            lockConnection = new NpgsqlConnection(connectionString);
            await lockConnection.OpenAsync(cancellationToken);
            var lockKey = tenant.Id.GetHashCode();
            await using (var lockCommand = lockConnection.CreateCommand())
            {
                lockCommand.CommandText = "SELECT pg_advisory_lock(@key)";
                lockCommand.Parameters.AddWithValue("key", lockKey);
                await lockCommand.ExecuteNonQueryAsync(cancellationToken);
            }

            if (options.DryRun)
            {
                var pending = await db.Database.GetPendingMigrationsAsync(cancellationToken);
                var pendingList = pending.ToList();
                stopwatch.Stop();

                var summary = pendingList.Count == 0
                    ? "up to date"
                    : $"{pendingList.Count} pending: {string.Join(", ", pendingList)}";

                return new TenantMigrationResult(tenant.Id, tenant.Key, MigrationOutcome.Skipped, (int)stopwatch.ElapsedMilliseconds, summary, null);
            }

            var appliedBefore = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).ToHashSet();
            await db.Database.MigrateAsync(cancellationToken);
            var appliedAfter = await db.Database.GetAppliedMigrationsAsync(cancellationToken);
            var newlyApplied = appliedAfter.Except(appliedBefore).ToList();

            stopwatch.Stop();

            var appliedSummary = newlyApplied.Count == 0
                ? "already up to date"
                : $"applied {newlyApplied.Count}: {string.Join(", ", newlyApplied)}";

            return new TenantMigrationResult(tenant.Id, tenant.Key, MigrationOutcome.Applied, (int)stopwatch.ElapsedMilliseconds, appliedSummary, null);
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            return new TenantMigrationResult(tenant.Id, tenant.Key, MigrationOutcome.Failed, (int)stopwatch.ElapsedMilliseconds, "failed", ex.Message);
        }
        finally
        {
            if (lockConnection is not null)
            {
                await lockConnection.DisposeAsync();
            }
        }
    }

    private static string BuildTenantConnectionString(Tenant tenant, MigratorOptions options)
    {
        var username = options.TenantUsername ?? Environment.GetEnvironmentVariable("DOTNET_TENANT_USERNAME") ?? "postgres";
        var password = options.TenantPassword ?? Environment.GetEnvironmentVariable("DOTNET_TENANT_PASSWORD") ?? "postgres";

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = tenant.DbHost,
            Port = tenant.DbPort,
            Database = tenant.DbName,
            Username = username,
            Password = password,
        };
        return builder.ConnectionString;
    }

    private sealed record TenantMigrationResult(
        Guid TenantId,
        string TenantKey,
        MigrationOutcome Outcome,
        int DurationMs,
        string MigrationSummary,
        string? ErrorMessage);
}
