namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Evicts a tenant's cached metadata everywhere it is held (this instance's L1,
/// the shared L2, and every other instance via the invalidation channel).
///
/// Exists as its own abstraction so callers that mutate a tenant - suspend,
/// reactivate, plan change, credential rotation - can invalidate without knowing
/// whether caching is even configured. Without it, CachedTenantStore.InvalidateAsync
/// was unreachable in production: nothing held a reference to the concrete
/// decorator, so a suspended tenant kept being served for up to L2Ttl, which is
/// exactly the window the SDD's invalidation design exists to close.
///
/// Always resolvable: when no cache is registered, NullTenantCacheControl makes
/// invalidation a no-op instead of forcing every caller to null-check.
/// </summary>
public interface ITenantCacheControl
{
    Task InvalidateAsync(string tenantKey, CancellationToken cancellationToken = default);
}

/// <summary>No-op used when tenant caching is not configured.</summary>
public sealed class NullTenantCacheControl : ITenantCacheControl
{
    public Task InvalidateAsync(string tenantKey, CancellationToken cancellationToken = default) => Task.CompletedTask;
}
