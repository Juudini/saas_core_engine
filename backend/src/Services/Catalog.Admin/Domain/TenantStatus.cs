namespace Catalog.Admin.Domain;

/// <summary>
/// Lifecycle status of a tenant. Suspended/Archived tenants are rejected by the
/// resolution middleware before any tenant database is touched.
/// </summary>
public enum TenantStatus
{
    Active = 0,
    Suspended = 1,
    Archived = 2,
}
