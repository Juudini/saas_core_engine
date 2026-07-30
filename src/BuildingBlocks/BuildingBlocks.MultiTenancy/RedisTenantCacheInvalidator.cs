using System.Text.Json;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Redis Pub/Sub based cache invalidator. Every API instance subscribes to the same
/// channel; when any instance invalidates a tenant, all instances (including the
/// publisher) evict their local L1 entry, keeping the fleet consistent without a
/// shared L1.
/// </summary>
public sealed class RedisTenantCacheInvalidator : ITenantCacheInvalidator, IDisposable
{
    private const string ChannelName = "tenant:invalidate";

    private readonly IConnectionMultiplexer _connectionMultiplexer;
    private readonly ILogger<RedisTenantCacheInvalidator> _logger;
    private readonly List<Func<string, Task>> _subscribers = new();
    private readonly object _subscribersLock = new();
    private ISubscriber? _subscriber;

    public RedisTenantCacheInvalidator(
        IConnectionMultiplexer connectionMultiplexer,
        ILogger<RedisTenantCacheInvalidator> logger)
    {
        _connectionMultiplexer = connectionMultiplexer;
        _logger = logger;

        _subscriber = _connectionMultiplexer.GetSubscriber();
        _subscriber.Subscribe(RedisChannel.Literal(ChannelName), OnMessage);
    }

    public async Task PublishInvalidationAsync(string tenantKey, CancellationToken cancellationToken = default)
    {
        var subscriber = _connectionMultiplexer.GetSubscriber();
        var payload = JsonSerializer.Serialize(new InvalidationMessage(tenantKey));
        await subscriber.PublishAsync(RedisChannel.Literal(ChannelName), payload);
    }

    public void Subscribe(Func<string, Task> onInvalidated)
    {
        lock (_subscribersLock)
        {
            _subscribers.Add(onInvalidated);
        }
    }

    private void OnMessage(RedisChannel channel, RedisValue value)
    {
        InvalidationMessage? message;
        try
        {
            message = JsonSerializer.Deserialize<InvalidationMessage>((string)value!);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to deserialize tenant invalidation message.");
            return;
        }

        if (message is null)
        {
            return;
        }

        Func<string, Task>[] callbacks;
        lock (_subscribersLock)
        {
            callbacks = _subscribers.ToArray();
        }

        foreach (var callback in callbacks)
        {
            _ = callback(message.TenantKey);
        }
    }

    public void Dispose()
    {
        _subscriber?.Unsubscribe(RedisChannel.Literal(ChannelName));
        _subscriber = null;
    }

    private sealed record InvalidationMessage(string TenantKey);
}
