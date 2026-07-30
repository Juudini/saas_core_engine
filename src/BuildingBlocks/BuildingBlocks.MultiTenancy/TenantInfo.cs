namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Immutable snapshot of everything the request pipeline needs to know about the
/// active tenant: identity, plan entitlements, and database coordinates. Produced
/// by ITenantStore and cached across the three cache layers.
/// </summary>
public sealed record TenantInfo
{
    public required TenantId Id { get; init; }

    /// <summary>Slug used for header/subdomain resolution, e.g. "acme".</summary>
    public required string Key { get; init; }

    public required string Name { get; init; }

    public required string PlanCode { get; init; }

    public required TenantStatus Status { get; init; }

    public required TenantDatabaseDescriptor Database { get; init; }

    public required IReadOnlySet<string> Features { get; init; }

    public required IReadOnlyDictionary<string, int> Quotas { get; init; }

    /// <summary>True only when the tenant can serve traffic (Active status).</summary>
    public bool IsOperational() => Status == TenantStatus.Active;
}
