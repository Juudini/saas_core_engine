namespace BuildingBlocks.MultiTenancy;

/// <summary>Thrown when no tenant matches the resolved key.</summary>
public sealed class TenantNotFoundException : Exception
{
    public string TenantKey { get; }

    public TenantNotFoundException(string tenantKey)
        : base($"No tenant found for key '{tenantKey}'.")
    {
        TenantKey = tenantKey;
    }
}

/// <summary>Thrown when the resolved tenant exists but is suspended.</summary>
public sealed class TenantSuspendedException : Exception
{
    public TenantId TenantId { get; }

    public TenantSuspendedException(TenantId tenantId)
        : base($"Tenant '{tenantId}' is suspended.")
    {
        TenantId = tenantId;
    }
}

/// <summary>
/// Thrown when a tenant's database cannot be reached (connection failure, circuit
/// open, timeout). Maps to 503 Service Unavailable - see SDD section 6.
/// </summary>
public sealed class TenantUnavailableException : Exception
{
    public TenantId TenantId { get; }

    public TenantUnavailableException(TenantId tenantId, Exception? innerException = null)
        : base($"Tenant '{tenantId}' database is currently unavailable.", innerException)
    {
        TenantId = tenantId;
    }
}

/// <summary>
/// Thrown when the active tenant's plan does not include the requested feature.
/// Maps to 403 Forbidden with a required_plan hint - never 404, see SDD section 4.
/// A 404 would hide the feature's existence and turn a sales moment into a
/// perceived bug.
/// </summary>
public sealed class FeatureNotAvailableException : Exception
{
    public string FeatureKey { get; }

    /// <summary>Best-effort hint at which plan would unlock this feature, if known.</summary>
    public string? RequiredPlan { get; }

    public FeatureNotAvailableException(string featureKey, string? requiredPlan = null)
        : base($"Feature '{featureKey}' is not available on the current plan.")
    {
        FeatureKey = featureKey;
        RequiredPlan = requiredPlan;
    }
}

/// <summary>
/// Thrown when creating a resource would exceed the tenant's plan quota for that
/// resource type. Maps to 403 Forbidden with the limit and current usage, so the
/// caller understands why the request was rejected rather than guessing.
/// </summary>
public sealed class QuotaExceededException : Exception
{
    public string QuotaKey { get; }

    public int Limit { get; }

    public int CurrentUsage { get; }

    public QuotaExceededException(string quotaKey, int limit, int currentUsage)
        : base($"Quota '{quotaKey}' exceeded: {currentUsage}/{limit} used.")
    {
        QuotaKey = quotaKey;
        Limit = limit;
        CurrentUsage = currentUsage;
    }
}
