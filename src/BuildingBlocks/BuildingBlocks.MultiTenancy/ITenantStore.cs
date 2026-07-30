namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Source of truth for tenant lookups. Implemented against the catalog database by
/// Catalog.Admin's EfCoreTenantStore. This abstraction is intentionally the only
/// thing BuildingBlocks.MultiTenancy knows about tenant persistence - it has no
/// dependency on Catalog.Admin or EF Core, so the library works with any tenant
/// source (JSON, Vault, another SaaS) and is trivially fakeable in tests.
/// </summary>
public interface ITenantStore
{
    Task<TenantInfo?> FindByKeyAsync(string key, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<TenantInfo>> ListAsync(TenantStatus? status = null, CancellationToken cancellationToken = default);
}
