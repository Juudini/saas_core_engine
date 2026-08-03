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
/// Thrown when a tenant's database coordinates are unusable: a host outside the
/// allowlist, a port out of range, a database name failing the configured
/// pattern, or an unknown CredentialRef.
///
/// A dedicated type rather than a bare InvalidOperationException so callers that
/// accept coordinates from an operator (the tenant admin API) can answer 400
/// with the reason, without also swallowing unrelated invalid-operation faults
/// and reporting internal failures as if they were the caller's fault.
/// </summary>
public sealed class InvalidTenantDatabaseDescriptorException : Exception
{
    public InvalidTenantDatabaseDescriptorException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// Thrown when admitting another tenant would exceed the process's aggregate
/// connection budget (MultiTenancyOptions.MaxTotalPoolSize).
///
/// Classified as an availability failure, so it answers 503 + Retry-After. That
/// is honest specifically because capacity here is reclaimable: TenantDataSourceReaper
/// releases tenants idle beyond DataSourceIdleTimeout, so a retry genuinely can
/// succeed. It would be the wrong answer if the ceiling were static - telling a
/// client to retry something that cannot succeed is the anti-pattern
/// TenantDatabaseFailureClassifier exists to prevent - so if you disable
/// reaping, expect this to be a persistent 503 for un-admitted tenants and size
/// MaxTotalPoolSize accordingly. The message names the knob either way.
/// </summary>
public sealed class TenantConnectionBudgetExceededException : Exception
{
    public TenantId TenantId { get; }

    public TenantConnectionBudgetExceededException(
        TenantId tenantId, int activeTenants, int perTenantPoolSize, int maxTotalPoolSize)
        : base($"Admitting tenant '{tenantId}' would commit {(activeTenants + 1) * perTenantPoolSize} connections " +
               $"across {activeTenants + 1} tenants, over the configured MaxTotalPoolSize of {maxTotalPoolSize}. " +
               "Raise MultiTenancy:MaxTotalPoolSize (and the cluster's max_connections), shorten " +
               "MultiTenancy:DataSourceIdleTimeout, or spread tenants across more instances.")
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
