namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Publishes cache invalidation notifications across all API instances when a
/// tenant's data changes (plan change, suspension, ...). Without this, a stale L1
/// entry in one instance would keep serving outdated tenant info until its TTL
/// expires - the Redis Pub/Sub channel closes that window immediately.
/// </summary>
public interface ITenantCacheInvalidator
{
    Task PublishInvalidationAsync(string tenantKey, CancellationToken cancellationToken = default);

    /// <summary>Registers a callback invoked whenever an invalidation is received (including ones this instance published).</summary>
    void Subscribe(Func<string, Task> onInvalidated);
}
