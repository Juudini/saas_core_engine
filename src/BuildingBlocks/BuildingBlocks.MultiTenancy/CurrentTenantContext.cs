using System.Diagnostics.CodeAnalysis;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Read-only view of the active tenant for the current request scope. Consumed by
/// controllers, the dynamic DbContext factory, and feature flag evaluation.
/// </summary>
public interface ICurrentTenantContext
{
    bool HasTenant { get; }

    /// <summary>Throws if no tenant has been set on this scope.</summary>
    TenantInfo Tenant { get; }

    bool TryGet([NotNullWhen(true)] out TenantInfo? tenant);
}

/// <summary>
/// Write side of the tenant context, used exclusively by TenantResolverMiddleware
/// to populate the scope after a successful resolution. Kept separate from
/// ICurrentTenantContext so application code cannot accidentally mutate it.
/// </summary>
public interface ITenantContextSetter
{
    void Set(TenantInfo tenant);
}

/// <summary>
/// Fixed tenant context for work outside an HTTP request (Tools.DbMigrator,
/// background jobs), where the tenant is passed explicitly rather than resolved
/// from the request. Lets components that expect an ambient tenant - notably
/// TenantResilienceConnectionInterceptor - work identically off-request.
/// </summary>
public sealed class StaticTenantContext : ICurrentTenantContext
{
    private readonly TenantInfo _tenant;

    public StaticTenantContext(TenantInfo tenant)
    {
        _tenant = tenant;
    }

    public bool HasTenant => true;

    public TenantInfo Tenant => _tenant;

    public bool TryGet([NotNullWhen(true)] out TenantInfo? tenant)
    {
        tenant = _tenant;
        return true;
    }
}

/// <summary>
/// Scoped implementation of the tenant context. One instance per HTTP request.
/// </summary>
public sealed class CurrentTenantContext : ICurrentTenantContext, ITenantContextSetter
{
    private TenantInfo? _tenant;

    public bool HasTenant => _tenant is not null;

    public TenantInfo Tenant => _tenant
        ?? throw new InvalidOperationException(
            "No tenant has been resolved for this scope. Ensure TenantResolverMiddleware " +
            "ran for this request, or use ITenantDbContextFactory for background work outside a request.");

    public bool TryGet([NotNullWhen(true)] out TenantInfo? tenant)
    {
        tenant = _tenant;
        return _tenant is not null;
    }

    public void Set(TenantInfo tenant)
    {
        // Write-once per scope: the middleware performs the claim cross-check
        // before calling Set, so allowing a second Set would let later code
        // silently repoint the request at a tenant that never passed that check.
        if (_tenant is not null && _tenant.Id != tenant.Id)
        {
            throw new InvalidOperationException(
                $"The tenant context for this scope is already set to '{_tenant.Key}' and cannot be " +
                $"repointed to '{tenant.Key}'. A request resolves its tenant exactly once.");
        }

        _tenant = tenant;
    }
}
