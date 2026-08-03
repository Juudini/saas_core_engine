using BuildingBlocks.MultiTenancy;

namespace BuildingBlocks.MultiTenancy.UnitTests;

/// <summary>
/// In-memory stand-in for the Redis Pub/Sub invalidator, so cache tests don't need
/// a real Redis instance. Invokes subscribers synchronously and locally, which is
/// sufficient to test CachedTenantStore's eviction behavior.
/// </summary>
internal sealed class FakeTenantCacheInvalidator : ITenantCacheInvalidator
{
    private readonly List<Func<string, Task>> _subscribers = new();

    public int PublishCount { get; private set; }

    /// <summary>How many subscriptions have been registered - the invalidation listener should add exactly one, ever.</summary>
    public int SubscriberCount => _subscribers.Count;

    public Task PublishInvalidationAsync(string tenantKey, CancellationToken cancellationToken = default)
    {
        PublishCount++;
        foreach (var subscriber in _subscribers)
        {
            _ = subscriber(tenantKey);
        }
        return Task.CompletedTask;
    }

    public void Subscribe(Func<string, Task> onInvalidated) => _subscribers.Add(onInvalidated);
}
