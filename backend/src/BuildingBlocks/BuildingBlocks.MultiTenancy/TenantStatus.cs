namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Lifecycle status of a tenant, mirrored from Catalog.Admin.Domain.TenantStatus.
/// Duplicated here (rather than referenced) to keep BuildingBlocks.MultiTenancy
/// free of any dependency on Catalog.Admin - see SDD section 2.
/// </summary>
public enum TenantStatus
{
    Active = 0,
    Suspended = 1,
    Archived = 2,
}
