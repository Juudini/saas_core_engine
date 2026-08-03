using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Three-layer cache in front of the catalog: L1 in-process IMemoryCache (fastest,
/// per-instance), L2 Redis IDistributedCache (shared across instances, survives
/// instance restarts), L3 the underlying ITenantStore (source of truth). A lookup
/// only reaches L3 on a full cache miss across the fleet, keeping tenant resolution
/// at O(1) under normal operation - see SDD section 6 ("Rendimiento") and the HTTP
/// flow diagram in the SDD.
///
/// Invalidation: on PublishInvalidationAsync (called after a catalog write), every
/// instance evicts its own L1 entry and removes the shared L2 entry, so the next
/// request repopulates from L3 with fresh data. A short L2/L1 TTL acts as a safety
/// net independent of invalidation delivery.
///
/// Receiving invalidations published by OTHER instances is deliberately not this
/// class's job: this store shares the lifetime of the ITenantStore it decorates
/// (Scoped when the inner store is EF-backed), so a subscription taken here would
/// be re-added on every request and would outlive the scope that created it.
/// TenantCacheInvalidationListener - a singleton started with the host - owns the
/// one process-wide subscription instead.
/// </summary>
public sealed class CachedTenantStore : ITenantStore, ITenantCacheControl
{
    private static readonly JsonSerializerOptions SerializerOptions = new()
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// One in-flight L3 lookup per tenant key, process-wide. Without it, the
    /// moment a popular tenant's entry expires every concurrent request for it
    /// misses together and stampedes the catalog - the load spike lands exactly
    /// when the cache was supposed to be protecting the database. Static because
    /// this store is Scoped: per-instance state would coordinate nothing.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> LookupGates = new();

    /// <summary>
    /// Timestamp of the most recent invalidation seen for a tenant key, used to
    /// discard a read that started before it. A lookup already in flight when a
    /// tenant is suspended would otherwise write the pre-commit row into L1/L2
    /// *after* the eviction ran, re-poisoning the cache for a full TTL - the
    /// exact staleness window invalidation exists to close.
    /// </summary>
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, long> InvalidationStamps = new();

    /// <summary>
    /// Records that a tenant's metadata changed, so any catalog read already in
    /// flight for it declines to cache what it read. Called both locally
    /// (InvalidateAsync) and by TenantCacheInvalidationListener when another
    /// instance publishes an invalidation - a read racing a remote suspension is
    /// just as capable of re-poisoning this instance's cache as a local one.
    /// </summary>
    internal static void MarkInvalidated(string normalizedKey) =>
        InvalidationStamps.AddOrUpdate(normalizedKey, 1, (_, previous) => previous + 1);

    private readonly ITenantStore _inner;
    private readonly IMemoryCache _l1;
    private readonly IDistributedCache _l2;
    private readonly ITenantCacheInvalidator _invalidator;
    private readonly ILogger<CachedTenantStore> _logger;
    private readonly MultiTenancyOptions _options;

    public CachedTenantStore(
        ITenantStore inner,
        IMemoryCache l1Cache,
        IDistributedCache l2Cache,
        ITenantCacheInvalidator invalidator,
        IOptions<MultiTenancyOptions> options,
        ILogger<CachedTenantStore> logger)
    {
        _inner = inner;
        _l1 = l1Cache;
        _l2 = l2Cache;
        _invalidator = invalidator;
        _logger = logger;
        _options = options.Value;
    }

    public async Task<TenantInfo?> FindByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        var normalizedKey = key.Trim().ToLowerInvariant();
        var l1CacheKey = L1Key(normalizedKey);

        if (_l1.TryGetValue(l1CacheKey, out TenantInfo? l1Hit))
        {
            return l1Hit;
        }

        // L2 is an optimization, never an availability dependency: a Redis
        // outage must degrade this to "resolve from the catalog", which is what
        // the system does when Redis is not configured at all. Letting the
        // exception escape turned an optional cache into a fleet-wide outage
        // for every tenant.
        //
        // Stamped like the L3 path below, and for the same reason - this is the
        // MORE common path, so guarding only L3 left the wider hole: a
        // suspension landing while an L2 read is in flight would evict an L1
        // entry that does not exist yet, and this promotion would then write the
        // pre-suspension row into L1 afterwards. With L2 already removed, no
        // further invalidation touches it, so the instance serves a suspended
        // tenant for the full L1 TTL.
        var stampBeforeL2 = InvalidationStamps.GetValueOrDefault(normalizedKey);
        var l2Bytes = await TryGetFromL2Async(normalizedKey, cancellationToken);
        if (l2Bytes is not null)
        {
            var fromL2 = Deserialize(l2Bytes);
            if (fromL2 is not null)
            {
                if (InvalidationStamps.GetValueOrDefault(normalizedKey) != stampBeforeL2)
                {
                    return LogAndReturnUncached(normalizedKey, fromL2, "L2 read");
                }

                StoreInL1(l1CacheKey, fromL2);
                return fromL2;
            }
        }

        // Single-flight the catalog read: concurrent misses for the same tenant
        // wait for the first one instead of all hitting L3 together.
        var gate = LookupGates.GetOrAdd(normalizedKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(cancellationToken);
        try
        {
            // The winner populated L1 while we waited - re-check before spending
            // a catalog round-trip of our own.
            if (_l1.TryGetValue(l1CacheKey, out TenantInfo? populated))
            {
                return populated;
            }

            // Read the invalidation stamp BEFORE the catalog round-trip, so a
            // mutation that lands while we are reading is detectable afterwards.
            var stampBeforeRead = InvalidationStamps.GetValueOrDefault(normalizedKey);

            var fromStore = await _inner.FindByKeyAsync(normalizedKey, cancellationToken);
            if (fromStore is null)
            {
                return null;
            }

            if (InvalidationStamps.GetValueOrDefault(normalizedKey) != stampBeforeRead)
            {
                // The tenant changed under us. Serve what we read - it was true
                // when the query ran - but do not cache it, so the next request
                // re-reads instead of us pinning a stale row for a full TTL.
                return LogAndReturnUncached(normalizedKey, fromStore, "catalog read");
            }

            // L1 first, then L2: writing L1 last meant an invalidation arriving
            // during the awaited Redis SET was invisible, and the stale row went
            // into L1 anyway - with L2 already removed, nothing would evict it
            // again for a full L1 TTL.
            StoreInL1(l1CacheKey, fromStore);
            await TryStoreInL2Async(normalizedKey, fromStore, cancellationToken);

            // Re-check AFTER the writes and undo them on a mismatch. The pre-write
            // check cannot see an invalidation that lands mid-write, and this is
            // the variant no other mechanism rescues: on an instance that did not
            // handle the admin call, the listener's own L1 eviction has already
            // run by the time this write happens.
            if (InvalidationStamps.GetValueOrDefault(normalizedKey) != stampBeforeRead)
            {
                _l1.Remove(l1CacheKey);
                await TryRemoveFromL2Async(normalizedKey, cancellationToken);
                return LogAndReturnUncached(normalizedKey, fromStore, "cache write");
            }

            return fromStore;
        }
        finally
        {
            gate.Release();
            // Keep the gate map bounded by the number of tenants being looked up
            // right now rather than every key ever seen (including garbage keys
            // from probes). Removing while another thread holds a reference is
            // safe: that thread still releases the instance it captured, and a
            // later arrival simply creates a fresh gate.
            if (gate.CurrentCount == 1)
            {
                LookupGates.TryRemove(new KeyValuePair<string, SemaphoreSlim>(normalizedKey, gate));
            }
        }
    }

    private TenantInfo LogAndReturnUncached(string normalizedKey, TenantInfo tenant, string during)
    {
        _logger.LogDebug(
            "Tenant '{TenantKey}' was invalidated during a {Phase}; serving the result uncached.",
            normalizedKey,
            during);
        return tenant;
    }

    private async Task TryRemoveFromL2Async(string normalizedKey, CancellationToken cancellationToken)
    {
        try
        {
            await _l2.RemoveAsync(L2Key(normalizedKey), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to remove a superseded L2 tenant cache entry.");
        }
    }

    private async Task<byte[]?> TryGetFromL2Async(string normalizedKey, CancellationToken cancellationToken)
    {
        try
        {
            return await _l2.GetAsync(L2Key(normalizedKey), cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "L2 tenant cache read failed; falling through to the catalog.");
            return null;
        }
    }

    private async Task TryStoreInL2Async(string normalizedKey, TenantInfo tenant, CancellationToken cancellationToken)
    {
        try
        {
            await StoreInL2Async(normalizedKey, tenant, cancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "L2 tenant cache write failed; the lookup still succeeded from the catalog.");
        }
    }

    public Task<IReadOnlyList<TenantInfo>> ListAsync(TenantStatus? status = null, CancellationToken cancellationToken = default)
        // Listing bypasses the cache: it is an administrative operation, not a
        // per-request hot path, so consistency matters more than latency here.
        => _inner.ListAsync(status, cancellationToken);

    /// <summary>Call after any catalog write that changes a tenant's data.</summary>
    public async Task InvalidateAsync(string tenantKey, CancellationToken cancellationToken = default)
    {
        var normalizedKey = tenantKey.Trim().ToLowerInvariant();

        // Local first, and unconditionally: nothing that can block or fail may
        // stand between this call and this instance ceasing to serve the stale
        // entry. Evicting L1 early can only ever cause a miss, never staleness.
        _l1.Remove(L1Key(normalizedKey));

        // Then the shared L2 entry, BEFORE the stamp is bumped, which leaves a
        // concurrent reader only two possibilities: it sees the removal (L2
        // miss, falls through to a fresh catalog read), or it sees the bump on
        // its post-read check and declines to cache. Bumping first left a gap
        // where a reader sampled the already-bumped stamp on both sides of an L2
        // hit that had not been removed yet, and so passed the guard with a
        // stale row.
        //
        // CancellationToken.None on purpose: the catalog write has already
        // committed, so there is nothing left to cancel, and a caller passing a
        // request-scoped token would otherwise abandon the whole invalidation on
        // a client disconnect - silently, since the filter below excludes
        // cancellation.
        try
        {
            await _l2.RemoveAsync(L2Key(normalizedKey), CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to remove the shared L2 entry for tenant '{TenantKey}'; other instances may serve " +
                "stale metadata until it expires.",
                normalizedKey);
        }

        MarkInvalidated(normalizedKey);

        // Again, after the bump: a reader whose cache write straddled it would
        // otherwise leave a fresh stale entry behind the one we already removed.
        _l1.Remove(L1Key(normalizedKey));

        try
        {
            await _invalidator.PublishInvalidationAsync(normalizedKey, CancellationToken.None);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Failed to publish invalidation for tenant '{TenantKey}'. This instance evicted its " +
                "local entry; other instances will serve stale metadata until their TTL expires.",
                normalizedKey);
        }
    }

    private void StoreInL1(string l1CacheKey, TenantInfo tenant)
        => _l1.Set(l1CacheKey, tenant, _options.L1Ttl);

    private async Task StoreInL2Async(string normalizedKey, TenantInfo tenant, CancellationToken cancellationToken)
    {
        var bytes = Serialize(tenant);
        await _l2.SetAsync(
            L2Key(normalizedKey),
            bytes,
            new DistributedCacheEntryOptions { AbsoluteExpirationRelativeToNow = _options.L2Ttl },
            cancellationToken);
    }

    private static string L1Key(string normalizedKey) => TenantCacheKeys.L1(normalizedKey);

    private static string L2Key(string normalizedKey) => TenantCacheKeys.L2(normalizedKey);

    private static byte[] Serialize(TenantInfo tenant) =>
        JsonSerializer.SerializeToUtf8Bytes(TenantInfoDto.FromDomain(tenant), SerializerOptions);

    private TenantInfo? Deserialize(byte[] bytes)
    {
        try
        {
            var dto = JsonSerializer.Deserialize<TenantInfoDto>(bytes, SerializerOptions);
            return dto?.ToDomain();
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Failed to deserialize cached tenant info from L2.");
            return null;
        }
    }

    /// <summary>
    /// JSON-friendly projection of TenantInfo. TenantInfo itself uses IReadOnlySet/
    /// IReadOnlyDictionary and a wrapped TenantId, none of which round-trip cleanly
    /// through System.Text.Json without a dedicated shape.
    /// </summary>
    private sealed record TenantInfoDto
    {
        public Guid Id { get; init; }
        public required string Key { get; init; }
        public required string Name { get; init; }
        public required string PlanCode { get; init; }
        public required string Status { get; init; }
        public required string DbHost { get; init; }
        public required int DbPort { get; init; }
        public required string DbName { get; init; }
        public required string CredentialRef { get; init; }
        public required List<string> Features { get; init; }
        public required Dictionary<string, int> Quotas { get; init; }

        public static TenantInfoDto FromDomain(TenantInfo tenant) => new()
        {
            Id = tenant.Id.Value,
            Key = tenant.Key,
            Name = tenant.Name,
            PlanCode = tenant.PlanCode,
            Status = tenant.Status.ToString(),
            DbHost = tenant.Database.Host,
            DbPort = tenant.Database.Port,
            DbName = tenant.Database.Database,
            CredentialRef = tenant.Database.CredentialRef,
            Features = tenant.Features.ToList(),
            Quotas = tenant.Quotas.ToDictionary(kv => kv.Key, kv => kv.Value),
        };

        public TenantInfo ToDomain() => new()
        {
            Id = TenantId.From(Id),
            Key = Key,
            Name = Name,
            PlanCode = PlanCode,
            // TryParse + JsonException keeps a drifted/renamed status inside the
            // Deserialize catch above: the entry self-heals as a cache miss
            // instead of throwing ArgumentException past it and 500ing the
            // tenant until L2 expiry.
            Status = Enum.TryParse<TenantStatus>(Status, ignoreCase: true, out var parsedStatus)
                ? parsedStatus
                : throw new JsonException($"Unknown TenantStatus '{Status}' in cached tenant payload."),
            Database = new TenantDatabaseDescriptor
            {
                Host = DbHost,
                Port = DbPort,
                Database = DbName,
                CredentialRef = CredentialRef,
            },
            // Mirror EfCoreTenantStore: entitlement keys compare case-insensitively.
            Features = Features.ToHashSet(StringComparer.OrdinalIgnoreCase),
            Quotas = new Dictionary<string, int>(Quotas, StringComparer.OrdinalIgnoreCase),
        };
    }
}
