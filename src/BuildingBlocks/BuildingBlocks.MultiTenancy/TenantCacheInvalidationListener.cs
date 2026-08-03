using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Cache key scheme shared by CachedTenantStore (which writes entries) and
/// TenantCacheInvalidationListener (which evicts them on invalidation messages).
/// </summary>
internal static class TenantCacheKeys
{
    internal static string L1(string normalizedKey) => $"tenant:l1:{normalizedKey}";

    internal static string L2(string normalizedKey) => $"tenant:meta:{normalizedKey}";
}


/// <summary>
/// Owns the single process-wide subscription to ITenantCacheInvalidator and evicts
/// the local L1 (and shared L2) entry whenever an invalidation for a tenant
/// arrives - including ones published by other API instances.
///
/// This is a Singleton started with the host, deliberately separate from
/// CachedTenantStore: the store shares the lifetime of the ITenantStore it
/// decorates (Scoped when the inner store is EF-backed), so subscribing from the
/// store's constructor would add one dead subscription per request, drop any
/// invalidation published before the first request, and hand a shared resource to
/// a per-request Dispose.
/// </summary>
public sealed class TenantCacheInvalidationListener : IHostedService
{
    private readonly ITenantCacheInvalidator _invalidator;
    private readonly IMemoryCache _l1;
    private readonly IDistributedCache _l2;
    private readonly ILogger<TenantCacheInvalidationListener> _logger;

    public TenantCacheInvalidationListener(
        ITenantCacheInvalidator invalidator,
        IMemoryCache l1Cache,
        IDistributedCache l2Cache,
        ILogger<TenantCacheInvalidationListener> logger)
    {
        _invalidator = invalidator;
        _l1 = l1Cache;
        _l2 = l2Cache;
        _logger = logger;
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        try
        {
            _invalidator.Subscribe(OnInvalidatedAsync);
        }
        catch (Exception ex)
        {
            // A hosted service that throws in StartAsync aborts host startup.
            // Redis being unreachable at boot must not do that: the cache is
            // documented as optional, and tenant resolution still works from
            // the catalog with L1/L2 TTLs as the consistency backstop. Losing
            // cross-instance invalidation is a degradation, not an outage.
            _logger.LogError(ex,
                "Could not subscribe to tenant cache invalidations. This instance will not receive " +
                "cross-instance invalidations; tenant metadata stays bounded by its cache TTLs.");
        }

        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    private async Task OnInvalidatedAsync(string tenantKey)
    {
        try
        {
            var normalizedKey = tenantKey.Trim().ToLowerInvariant();

            // Stamp before evicting, so a catalog read already in flight on this
            // instance discards its result rather than writing back the row the
            // publishing instance has already changed.
            CachedTenantStore.MarkInvalidated(normalizedKey);
            _l1.Remove(TenantCacheKeys.L1(normalizedKey));

            // The publishing instance already removed the shared L2 entry, but
            // removing again is idempotent and covers invalidators whose publisher
            // does not (e.g. an external admin process publishing directly).
            await _l2.RemoveAsync(TenantCacheKeys.L2(normalizedKey));
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Failed to evict local cache for tenant '{TenantKey}' after invalidation.", tenantKey);
        }
    }
}
