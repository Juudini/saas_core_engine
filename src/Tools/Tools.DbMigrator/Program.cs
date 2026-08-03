using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using BuildingBlocks.MultiTenancy;
using Catalog.Admin.Domain;
using Catalog.Admin.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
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
/// Connection strings are built through the same ITenantCredentialProvider the
/// API uses, so the host allowlist, the database-name pattern, and the
/// CredentialRef indirection apply here too. This tool previously assembled
/// connection strings straight from catalog rows with a postgres/postgres
/// fallback, which meant a tampered row could point it at any host - reopening
/// the exact attack the API's credential layer exists to close.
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
        MigratorOptions options;
        try
        {
            options = MigratorOptions.Parse(args);
        }
        catch (ArgumentException ex)
        {
            Console.Error.WriteLine(ex.Message);
            return 2;
        }

        var configuration = new ConfigurationBuilder()
            .AddJsonFile("appsettings.json", optional: true)
            .AddEnvironmentVariables()
            .AddCommandLine(args)
            .Build();

        var catalogConnectionString = configuration.GetConnectionString("Catalog")
            ?? Environment.GetEnvironmentVariable("DOTNET_CATALOG_CONNECTION")
            ?? "Host=localhost;Port=5433;Database=saas_catalog;Username=postgres;Password=postgres";

        var credentialOptions = new TenantCredentialOptions();
        configuration.GetSection(TenantCredentialOptions.SectionName).Bind(credentialOptions);
        var credentialProvider = new TenantCredentialProvider(Options.Create(credentialOptions));

        var catalogOptions = new DbContextOptionsBuilder<CatalogDbContext>()
            .UseNpgsql(catalogConnectionString)
            .Options;

        List<Tenant> tenants;
        await using (var catalogDb = new CatalogDbContext(catalogOptions))
        {
            var query = catalogDb.Tenants.Include(t => t.Plan)
                .Where(t => t.Status == Catalog.Admin.Domain.TenantStatus.Active);
            if (!string.IsNullOrWhiteSpace(options.TenantKey))
            {
                query = query.Where(t => t.Key == options.TenantKey);
            }

            tenants = await query.ToListAsync();
        }

        if (tenants.Count == 0)
        {
            if (options.TenantKey is not null)
            {
                // Exit 1, not 0: a deploy pipeline asking for one specific tenant
                // and getting "no such active tenant" has NOT migrated anything,
                // and previously went green anyway.
                Console.Error.WriteLine($"No active tenant found with key '{options.TenantKey}'.");
                return 1;
            }

            Console.WriteLine("No active tenants found in the catalog.");
            return 0;
        }

        Console.WriteLine($"{(options.DryRun ? "[DRY RUN] " : "")}Processing {tenants.Count} active tenant(s) with parallelism={options.Parallelism}...");

        var results = new System.Collections.Concurrent.ConcurrentBag<TenantMigrationResult>();

        await Parallel.ForEachAsync(
            tenants,
            new ParallelOptions { MaxDegreeOfParallelism = options.Parallelism },
            async (tenant, cancellationToken) =>
            {
                var result = await MigrateTenantAsync(tenant, options, credentialProvider, cancellationToken);
                results.Add(result);

                // Recorded per tenant, as soon as it finishes. Writing the whole
                // batch at the end meant a crash - or one oversized row - lost
                // the entire audit trail after the schema changes had already
                // been applied.
                await RecordOutcomeAsync(catalogOptions, result, options, cancellationToken);
            });

        var failures = results.Where(r => r.Outcome == MigrationOutcome.Failed).ToList();

        Console.WriteLine();
        Console.WriteLine("Summary:");
        foreach (var result in results.OrderBy(r => r.TenantKey, StringComparer.Ordinal))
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

    private static async Task RecordOutcomeAsync(
        DbContextOptions<CatalogDbContext> catalogOptions,
        TenantMigrationResult result,
        MigratorOptions options,
        CancellationToken cancellationToken)
    {
        if (options.DryRun)
        {
            return; // dry-run never writes to tenant_migration_history
        }

        try
        {
            await using var catalogDb = new CatalogDbContext(catalogOptions);
            catalogDb.TenantMigrationHistories.Add(new TenantMigrationHistory
            {
                TenantId = result.TenantId,
                MigrationId = result.MigrationSummary,
                Outcome = result.Outcome,
                DurationMs = result.DurationMs,
                ErrorMessage = result.ErrorMessage,
                AppliedAt = DateTimeOffset.UtcNow,
            });

            if (result.Outcome == MigrationOutcome.Applied && result.SchemaVersion is not null)
            {
                // Answers "what schema is this tenant on?" from the catalog,
                // without connecting to every tenant database.
                var tenant = await catalogDb.Tenants.FirstOrDefaultAsync(t => t.Id == result.TenantId, cancellationToken);
                if (tenant is not null)
                {
                    tenant.SchemaVersion = result.SchemaVersion;
                    tenant.UpdatedAt = DateTimeOffset.UtcNow;
                }
            }

            await catalogDb.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // The migration itself already succeeded or failed; losing the audit
            // row must not change that outcome, but it must be loud.
            Console.Error.WriteLine(
                $"  WARNING: could not record migration history for '{result.TenantKey}': {ex.Message}");
        }
    }

    private static async Task<TenantMigrationResult> MigrateTenantAsync(
        Tenant tenant,
        MigratorOptions options,
        ITenantCredentialProvider credentialProvider,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        NpgsqlConnection? lockConnection = null;

        try
        {
            var connectionString = BuildTenantConnectionString(tenant, credentialProvider, options);

            var dbOptions = new DbContextOptionsBuilder<BillingDbContext>()
                .UseNpgsql(connectionString, npg =>
                {
                    npg.MigrationsHistoryTable("__EFMigrationsHistory");
                    // DDL on a large table can take far longer than the 30s
                    // default; timing out mid-batch is exactly the partial
                    // migration this tool cannot repair.
                    npg.CommandTimeout((int)options.CommandTimeout.TotalSeconds);
                })
                .Options;

            await using var db = new BillingDbContext(dbOptions);

            // pg_try_advisory_lock keyed by a STABLE hash of the tenant id
            // prevents two concurrent instances of this tool (e.g. two deploys
            // racing) from migrating the same tenant database at once.
            // Guid.GetHashCode() was not usable here: it is randomized per
            // process, so two migrator processes computed different keys for
            // the same tenant and never actually excluded each other.
            lockConnection = new NpgsqlConnection(connectionString);
            await lockConnection.OpenAsync(cancellationToken);
            var lockKey = StableAdvisoryLockKey(tenant.Id);

            if (!await TryAcquireLockAsync(lockConnection, lockKey, options.LockTimeout, cancellationToken))
            {
                stopwatch.Stop();
                return new TenantMigrationResult(tenant.Id, tenant.Key, MigrationOutcome.Skipped,
                    (int)stopwatch.ElapsedMilliseconds,
                    "skipped: another migrator holds this tenant's lock", null, null);
            }

            if (options.DryRun)
            {
                var pending = (await db.Database.GetPendingMigrationsAsync(cancellationToken)).ToList();
                stopwatch.Stop();

                var summary = pending.Count == 0
                    ? "up to date"
                    : $"{pending.Count} pending: {string.Join(", ", pending)}";

                return new TenantMigrationResult(tenant.Id, tenant.Key, MigrationOutcome.Skipped,
                    (int)stopwatch.ElapsedMilliseconds, summary, null, null);
            }

            var appliedBefore = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).ToHashSet(StringComparer.Ordinal);
            await db.Database.MigrateAsync(cancellationToken);
            var appliedAfter = (await db.Database.GetAppliedMigrationsAsync(cancellationToken)).ToList();
            var newlyApplied = appliedAfter.Except(appliedBefore, StringComparer.Ordinal).ToList();

            stopwatch.Stop();

            var appliedSummary = newlyApplied.Count == 0
                ? "already up to date"
                : $"applied {newlyApplied.Count}: {string.Join(", ", newlyApplied)}";

            return new TenantMigrationResult(tenant.Id, tenant.Key, MigrationOutcome.Applied,
                (int)stopwatch.ElapsedMilliseconds, appliedSummary, null,
                appliedAfter.LastOrDefault());
        }
        catch (Exception ex)
        {
            stopwatch.Stop();
            // Full chain, not just ex.Message: Npgsql/EF wrap the real cause, so
            // the outermost message was routinely the useless generic wrapper.
            return new TenantMigrationResult(tenant.Id, tenant.Key, MigrationOutcome.Failed,
                (int)stopwatch.ElapsedMilliseconds, "failed", DescribeExceptionChain(ex), null);
        }
        finally
        {
            if (lockConnection is not null)
            {
                // Explicit unlock: the connection goes back to the pool rather
                // than closing, and a pooled reset does not reliably drop
                // session-level advisory locks.
                await TryReleaseLockAsync(lockConnection, StableAdvisoryLockKey(tenant.Id));
                await lockConnection.DisposeAsync();
            }
        }
    }

    private static async Task<bool> TryAcquireLockAsync(
        NpgsqlConnection connection,
        long lockKey,
        TimeSpan timeout,
        CancellationToken cancellationToken)
    {
        // Poll pg_try_advisory_lock instead of blocking in pg_advisory_lock:
        // the blocking form waits inside a statement, so lock contention hit
        // the command timeout and was recorded as a spurious "Failed" for a
        // tenant whose database was perfectly healthy.
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            await using (var command = connection.CreateCommand())
            {
                command.CommandText = "SELECT pg_try_advisory_lock(@key)";
                command.Parameters.AddWithValue("key", lockKey);
                if (await command.ExecuteScalarAsync(cancellationToken) is true)
                {
                    return true;
                }
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                return false;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), cancellationToken);
        }
    }

    private static async Task TryReleaseLockAsync(NpgsqlConnection connection, long lockKey)
    {
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT pg_advisory_unlock(@key)";
            command.Parameters.AddWithValue("key", lockKey);
            await command.ExecuteScalarAsync();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"  WARNING: failed to release advisory lock: {ex.Message}");
        }
    }

    /// <summary>
    /// Deterministic 64-bit advisory lock key for a tenant. Must be stable
    /// across processes and runtime versions - two migrator runs only exclude
    /// each other if they compute the same key for the same tenant.
    /// </summary>
    private static long StableAdvisoryLockKey(Guid tenantId)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(tenantId.ToString("N")));
        return BitConverter.ToInt64(hash, 0);
    }

    private static string DescribeExceptionChain(Exception exception)
    {
        var messages = new List<string>();
        for (var current = exception; current is not null; current = current.InnerException)
        {
            messages.Add($"{current.GetType().Name}: {current.Message}");
        }

        return string.Join(" -> ", messages);
    }

    private static string BuildTenantConnectionString(
        Tenant tenant,
        ITenantCredentialProvider credentialProvider,
        MigratorOptions options)
    {
        var builder = credentialProvider.Build(new TenantDatabaseDescriptor
        {
            Host = tenant.DbHost,
            Port = tenant.DbPort,
            Database = tenant.DbName,
            CredentialRef = tenant.CredentialRef,
        });

        builder.CommandTimeout = (int)options.CommandTimeout.TotalSeconds;
        return builder.ConnectionString;
    }

    private sealed record TenantMigrationResult(
        Guid TenantId,
        string TenantKey,
        MigrationOutcome Outcome,
        int DurationMs,
        string MigrationSummary,
        string? ErrorMessage,
        string? SchemaVersion);
}
