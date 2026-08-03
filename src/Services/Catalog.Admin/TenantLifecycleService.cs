using System.Text.Json;
using BuildingBlocks.MultiTenancy;
using Catalog.Admin.Domain;
using Catalog.Admin.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Catalog.Admin;

/// <summary>
/// The write side of the catalog: provisioning, suspension, reactivation, plan
/// changes and offboarding. Previously the catalog was read-only in code - the
/// only documented way to suspend a tenant was a manual UPDATE, which bypassed
/// cache invalidation entirely and left every API instance serving the suspended
/// tenant for up to L2Ttl.
///
/// Every mutation here does three things together: write the row, append a
/// TenantEvent (the audit log that was modeled but never written), and invalidate
/// the tenant's cached metadata across the fleet.
/// </summary>
public sealed class TenantLifecycleService
{
    private readonly CatalogDbContext _db;
    private readonly ITenantCacheControl _cacheControl;
    private readonly ITenantDataSourceProvider _dataSources;
    private readonly TimeProvider _timeProvider;

    private readonly ITenantCredentialProvider _credentialProvider;

    public TenantLifecycleService(
        CatalogDbContext db,
        ITenantCacheControl cacheControl,
        ITenantDataSourceProvider dataSources,
        ITenantCredentialProvider credentialProvider,
        TimeProvider timeProvider)
    {
        _db = db;
        _cacheControl = cacheControl;
        _dataSources = dataSources;
        _credentialProvider = credentialProvider;
        _timeProvider = timeProvider;
    }

    public async Task<Tenant?> FindAsync(string tenantKey, CancellationToken cancellationToken = default)
    {
        var normalizedKey = tenantKey.Trim().ToLowerInvariant();
        return await _db.Tenants
            .Include(t => t.Plan)
            .FirstOrDefaultAsync(t => t.Key == normalizedKey, cancellationToken);
    }

    public Task<bool> PlanExistsAsync(string planCode, CancellationToken cancellationToken = default) =>
        _db.Plans.AsNoTracking().AnyAsync(p => p.Code == planCode, cancellationToken);

    public Task<Tenant?> SuspendAsync(string tenantKey, string? reason, CancellationToken cancellationToken = default) =>
        ChangeStatusAsync(tenantKey, Domain.TenantStatus.Suspended, reason, cancellationToken);

    public Task<Tenant?> ReactivateAsync(string tenantKey, CancellationToken cancellationToken = default) =>
        ChangeStatusAsync(tenantKey, Domain.TenantStatus.Active, null, cancellationToken);

    public Task<Tenant?> ArchiveAsync(string tenantKey, string? reason, CancellationToken cancellationToken = default) =>
        ChangeStatusAsync(tenantKey, Domain.TenantStatus.Archived, reason, cancellationToken);

    /// <summary>
    /// Moves a tenant to a different plan, changing its features and quotas.
    /// Returns null if the tenant does not exist; throws if the plan does not.
    /// </summary>
    public async Task<Tenant?> ChangePlanAsync(string tenantKey, string planCode, CancellationToken cancellationToken = default)
    {
        var tenant = await FindAsync(tenantKey, cancellationToken);
        if (tenant is null)
        {
            return null;
        }

        var plan = await _db.Plans.FirstOrDefaultAsync(p => p.Code == planCode, cancellationToken)
            ?? throw new InvalidOperationException($"No plan found with code '{planCode}'.");

        var previousPlanCode = tenant.Plan.Code;
        tenant.PlanId = plan.Id;
        tenant.UpdatedAt = _timeProvider.GetUtcNow();

        AppendEvent(tenant, "tenant.plan_changed", new { from = previousPlanCode, to = plan.Code });
        await _db.SaveChangesAsync(cancellationToken);
        await _cacheControl.InvalidateAsync(tenant.Key, cancellationToken);

        return tenant;
    }

    /// <summary>
    /// Repoints a tenant at different database coordinates or credentials, then
    /// drops the cached NpgsqlDataSource so the next request reconnects with the
    /// new ones instead of using the pool built from the old coordinates.
    /// </summary>
    public async Task<Tenant?> RotateDatabaseAsync(
        string tenantKey,
        string? dbHost,
        int? dbPort,
        string? dbName,
        string? credentialRef,
        CancellationToken cancellationToken = default)
    {
        var tenant = await FindAsync(tenantKey, cancellationToken);
        if (tenant is null)
        {
            return null;
        }

        var before = new { tenant.DbHost, tenant.DbPort, tenant.DbName, tenant.CredentialRef };

        var proposed = new TenantDatabaseDescriptor
        {
            Host = dbHost ?? tenant.DbHost,
            Port = dbPort ?? tenant.DbPort,
            Database = dbName ?? tenant.DbName,
            CredentialRef = credentialRef ?? tenant.CredentialRef,
        };

        // Validate through the same provider the connection layer uses BEFORE
        // committing. Writing coordinates it will later refuse - a host outside
        // the allowlist, a database name failing the pattern, an unknown
        // CredentialRef - answered 200 OK and then broke every request for that
        // tenant, with the catalog row saying the rotation had succeeded.
        _credentialProvider.Build(proposed);

        tenant.DbHost = proposed.Host;
        tenant.DbPort = proposed.Port;
        tenant.DbName = proposed.Database;
        tenant.CredentialRef = proposed.CredentialRef;
        tenant.UpdatedAt = _timeProvider.GetUtcNow();

        AppendEvent(tenant, "tenant.database_rotated", new
        {
            from = before,
            to = new { tenant.DbHost, tenant.DbPort, tenant.DbName, tenant.CredentialRef },
        });

        await _db.SaveChangesAsync(cancellationToken);
        await _cacheControl.InvalidateAsync(tenant.Key, cancellationToken);
        _dataSources.Evict(TenantId.From(tenant.Id));

        return tenant;
    }

    private async Task<Tenant?> ChangeStatusAsync(
        string tenantKey,
        Domain.TenantStatus status,
        string? reason,
        CancellationToken cancellationToken)
    {
        var tenant = await FindAsync(tenantKey, cancellationToken);
        if (tenant is null)
        {
            return null;
        }

        var previousStatus = tenant.Status;
        var now = _timeProvider.GetUtcNow();
        tenant.Status = status;
        tenant.UpdatedAt = now;
        tenant.SuspendedAt = status == Domain.TenantStatus.Active ? null : now;

        AppendEvent(tenant, $"tenant.{status.ToString().ToLowerInvariant()}",
            new { from = previousStatus.ToString(), to = status.ToString(), reason });

        await _db.SaveChangesAsync(cancellationToken);

        // Invalidate AFTER the commit: publishing first would let another
        // instance repopulate its cache from the pre-commit row and stay stale.
        await _cacheControl.InvalidateAsync(tenant.Key, cancellationToken);

        if (status != Domain.TenantStatus.Active)
        {
            // Drop the pooled connections too - a suspended tenant should not
            // keep holding open connections to its database.
            _dataSources.Evict(TenantId.From(tenant.Id));
        }

        return tenant;
    }

    private void AppendEvent(Tenant tenant, string eventType, object payload)
    {
        _db.TenantEvents.Add(new TenantEvent
        {
            TenantId = tenant.Id,
            EventType = eventType,
            Payload = JsonSerializer.Serialize(payload),
            OccurredAt = _timeProvider.GetUtcNow(),
        });
    }
}
