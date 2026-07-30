namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Evaluates plan entitlements (features and quotas) for the active tenant.
/// Deliberately a bespoke implementation rather than Microsoft.FeatureManagement:
/// that library targets rollouts/percentage-based flags over app configuration,
/// not subscription entitlements read from a catalog row already cached in
/// TenantInfo - see SDD section 4. Evaluation here is a set membership check in
/// O(1), no extra indirection needed.
/// </summary>
public interface IFeatureFlagService
{
    bool IsEnabled(string featureKey);

    /// <summary>Returns the configured limit for a quota, or null if the tenant's plan does not define it. -1 means unlimited.</summary>
    int? GetQuota(string quotaKey);

    /// <summary>Throws FeatureNotAvailableException if the feature is not enabled for the active tenant's plan.</summary>
    void EnsureEnabled(string featureKey);

    /// <summary>Throws QuotaExceededException if adding one more unit of usage would exceed the quota. A limit of -1 (unlimited) never throws.</summary>
    void EnsureWithinQuota(string quotaKey, int currentUsage);
}

/// <summary>
/// Default IFeatureFlagService backed by the active tenant's TenantInfo.Features/
/// Quotas, populated by ITenantStore from the catalog's plan_features/plan_quotas
/// tables (see Catalog.Admin.EfCoreTenantStore).
/// </summary>
public sealed class PlanFeatureFlagService : IFeatureFlagService
{
    private readonly ICurrentTenantContext _tenantContext;

    public PlanFeatureFlagService(ICurrentTenantContext tenantContext)
    {
        _tenantContext = tenantContext;
    }

    public bool IsEnabled(string featureKey) => _tenantContext.Tenant.Features.Contains(featureKey);

    public int? GetQuota(string quotaKey) =>
        _tenantContext.Tenant.Quotas.TryGetValue(quotaKey, out var limit) ? limit : null;

    public void EnsureEnabled(string featureKey)
    {
        if (!IsEnabled(featureKey))
        {
            throw new FeatureNotAvailableException(featureKey);
        }
    }

    public void EnsureWithinQuota(string quotaKey, int currentUsage)
    {
        var limit = GetQuota(quotaKey);
        if (limit is null || limit == -1)
        {
            return; // no quota configured, or explicitly unlimited
        }

        if (currentUsage >= limit)
        {
            throw new QuotaExceededException(quotaKey, limit.Value, currentUsage);
        }
    }
}
