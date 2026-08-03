using BuildingBlocks.MultiTenancy;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace BuildingBlocks.MultiTenancy.UnitTests;

/// <summary>
/// Acceptance: verifies the three-layer cache (L1 in-process -> L2 shared ->
/// L3 catalog) only reaches L3 on a genuine miss, and that invalidation evicts L1
/// so a subsequent read is not served stale data. L2 is exercised with the real
/// MemoryDistributedCache (the official in-memory IDistributedCache implementation)
/// rather than a fake, so the test covers actual (de)serialization through
/// CachedTenantStore's JSON DTO - the layer most likely to break silently.
/// </summary>
public sealed class CachedTenantStoreTests
{
    private static CachedTenantStore CreateSut(
        FakeTenantStore innerStore,
        out FakeTenantCacheInvalidator invalidator,
        out IMemoryCache l1)
    {
        l1 = new MemoryCache(new MemoryCacheOptions());
        var l2 = new MemoryDistributedCache(
            Options.Create(new MemoryDistributedCacheOptions()));
        invalidator = new FakeTenantCacheInvalidator();
        var options = Options.Create(new MultiTenancyOptions());

        // In the host, the listener is a hosted service started once at startup;
        // starting it here mirrors that so cross-instance invalidation tests see
        // the same wiring production does.
        var listener = new TenantCacheInvalidationListener(
            invalidator,
            l1,
            l2,
            NullLogger<TenantCacheInvalidationListener>.Instance);
        listener.StartAsync(CancellationToken.None).GetAwaiter().GetResult();

        return new CachedTenantStore(
            innerStore,
            l1,
            l2,
            invalidator,
            options,
            NullLogger<CachedTenantStore>.Instance);
    }

    [Fact]
    public async Task First_Lookup_Misses_All_Layers_And_Falls_Through_To_The_Store()
    {
        var tenant = FakeTenantStore.CreateSample();
        var inner = new FakeTenantStore().Add(tenant);
        var sut = CreateSut(inner, out _, out _);

        var result = await sut.FindByKeyAsync("acme");

        result.Should().NotBeNull();
        result!.Key.Should().Be("acme");
        inner.FindByKeyCallCount.Should().Be(1);
    }

    [Fact]
    public async Task Repeated_Lookups_Hit_L1_And_Never_Reach_The_Store_Again()
    {
        var tenant = FakeTenantStore.CreateSample();
        var inner = new FakeTenantStore().Add(tenant);
        var sut = CreateSut(inner, out _, out _);

        await sut.FindByKeyAsync("acme");
        for (var i = 0; i < 1000; i++)
        {
            await sut.FindByKeyAsync("acme");
        }

        // Exactly one store hit across 1001 resolutions - the O(1)-in-the-warm-path
        // guarantee described in the SDD.
        inner.FindByKeyCallCount.Should().Be(1);
    }

    [Fact]
    public async Task L2_Hit_Populates_L1_Without_Touching_The_Store_Again()
    {
        var tenant = FakeTenantStore.CreateSample();
        var inner = new FakeTenantStore().Add(tenant);
        var sut = CreateSut(inner, out _, out var l1);

        await sut.FindByKeyAsync("acme"); // populates L1 + L2, 1 store hit
        l1.Remove("tenant:l1:acme");      // simulate L1 eviction (TTL/instance restart) while L2 survives

        var result = await sut.FindByKeyAsync("acme");

        result.Should().NotBeNull();
        inner.FindByKeyCallCount.Should().Be(1); // still just the original miss - served from L2
    }

    [Fact]
    public async Task Unknown_Tenant_Returns_Null_Without_Caching_A_Negative_Result()
    {
        var inner = new FakeTenantStore();
        var sut = CreateSut(inner, out _, out _);

        var result = await sut.FindByKeyAsync("does-not-exist");

        result.Should().BeNull();
        inner.FindByKeyCallCount.Should().Be(1);
    }

    [Fact]
    public async Task Invalidate_Evicts_L1_So_The_Next_Read_Reaches_The_Store_Again()
    {
        var tenant = FakeTenantStore.CreateSample();
        var inner = new FakeTenantStore().Add(tenant);
        var sut = CreateSut(inner, out var invalidator, out _);

        await sut.FindByKeyAsync("acme");
        await sut.InvalidateAsync("acme");
        await sut.FindByKeyAsync("acme");

        inner.FindByKeyCallCount.Should().Be(2);
        invalidator.PublishCount.Should().Be(1);
    }

    [Fact]
    public async Task Invalidation_Received_From_Another_Instance_Also_Evicts_L1()
    {
        // Simulates a different API instance publishing the invalidation: this
        // instance's CachedTenantStore only observes it via the subscription,
        // never calls InvalidateAsync itself.
        var tenant = FakeTenantStore.CreateSample();
        var inner = new FakeTenantStore().Add(tenant);
        var sut = CreateSut(inner, out var invalidator, out _);

        await sut.FindByKeyAsync("acme");
        await invalidator.PublishInvalidationAsync("acme");
        await sut.FindByKeyAsync("acme");

        inner.FindByKeyCallCount.Should().Be(2);
    }

    [Fact]
    public async Task Concurrent_Misses_For_One_Tenant_Reach_The_Store_Once()
    {
        // Cache stampede: the instant a popular tenant's entry expires, every
        // concurrent request for it misses together and hits the catalog at the
        // same moment - the load spike lands exactly when the cache was supposed
        // to be shielding the database.
        var inner = new FakeTenantStore().Add(FakeTenantStore.CreateSample()).WithLookupDelay(TimeSpan.FromMilliseconds(60));
        var sut = CreateSut(inner, out _, out _);
        using var startGate = new ManualResetEventSlim(false);

        var lookups = Enumerable.Range(0, 24).Select(_ => Task.Run(async () =>
        {
            startGate.Wait();
            return await sut.FindByKeyAsync("acme");
        })).ToArray();

        startGate.Set();
        var results = await Task.WhenAll(lookups);

        results.Should().OnlyContain(t => t != null && t.Key == "acme");
        inner.FindByKeyCallCount.Should().Be(1, "concurrent misses are single-flighted through one catalog read");
    }

    [Fact]
    public async Task Concurrent_Misses_For_Different_Tenants_Are_Not_Serialized_Against_Each_Other()
    {
        // The single-flight gate must be per key: one gate for everything would
        // turn every cache miss in the fleet into a queue behind one slow tenant.
        var inner = new FakeTenantStore()
            .Add(FakeTenantStore.CreateSample("acme"))
            .Add(FakeTenantStore.CreateSample("globex"))
            .WithLookupDelay(TimeSpan.FromMilliseconds(150));
        var sut = CreateSut(inner, out _, out _);

        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        await Task.WhenAll(sut.FindByKeyAsync("acme"), sut.FindByKeyAsync("globex"));
        stopwatch.Stop();

        inner.FindByKeyCallCount.Should().Be(2);
        stopwatch.Elapsed.Should().BeLessThan(TimeSpan.FromMilliseconds(280),
            "two different tenants must resolve concurrently, not one after the other");
    }

    [Fact]
    public async Task Invalidation_Evicts_L1_Even_When_The_Shared_Cache_Is_Unreachable()
    {
        // A Redis outage must not stop this instance from ceasing to serve the
        // stale entry. Nothing that can block or throw may sit between the call
        // and the local eviction - and a cancelled token must not silently
        // abandon the whole invalidation either.
        var tenant = FakeTenantStore.CreateSample();
        var inner = new FakeTenantStore().Add(tenant);
        var l1 = new MemoryCache(new MemoryCacheOptions());
        var l2 = new ThrowingDistributedCache();
        var invalidator = new FakeTenantCacheInvalidator();
        var sut = new CachedTenantStore(
            inner, l1, l2, invalidator, Options.Create(new MultiTenancyOptions()),
            NullLogger<CachedTenantStore>.Instance);

        await sut.FindByKeyAsync("acme");
        l1.TryGetValue("tenant:l1:acme", out TenantInfo? _).Should().BeTrue();

        await sut.InvalidateAsync("acme", new CancellationToken(canceled: true));

        l1.TryGetValue("tenant:l1:acme", out TenantInfo? _).Should().BeFalse(
            "the local entry must be dropped regardless of Redis or the caller's token");
        invalidator.PublishCount.Should().Be(1, "the fleet must still be told");
    }

    /// <summary>IDistributedCache whose every operation fails, standing in for an unreachable Redis.</summary>
    private sealed class ThrowingDistributedCache : IDistributedCache
    {
        public byte[]? Get(string key) => throw new InvalidOperationException("unreachable");

        public Task<byte[]?> GetAsync(string key, CancellationToken token = default) =>
            throw new InvalidOperationException("unreachable");

        public void Refresh(string key) => throw new InvalidOperationException("unreachable");

        public Task RefreshAsync(string key, CancellationToken token = default) =>
            throw new InvalidOperationException("unreachable");

        public void Remove(string key) => throw new InvalidOperationException("unreachable");

        public Task RemoveAsync(string key, CancellationToken token = default) =>
            throw new InvalidOperationException("unreachable");

        public void Set(string key, byte[] value, DistributedCacheEntryOptions options) =>
            throw new InvalidOperationException("unreachable");

        public Task SetAsync(string key, byte[] value, DistributedCacheEntryOptions options, CancellationToken token = default) =>
            throw new InvalidOperationException("unreachable");
    }

    [Fact]
    public void Store_Instances_Never_Subscribe_To_The_Invalidator()
    {
        // Regression guard for the scoped-decorator lifetime bug: CachedTenantStore
        // shares the (typically Scoped) lifetime of the store it decorates, so a
        // subscription taken in its constructor would grow by one per request and
        // its Dispose would tear down the shared Redis subscription after the very
        // first request. Only the singleton TenantCacheInvalidationListener may
        // subscribe - exactly once, at host startup.
        var inner = new FakeTenantStore().Add(FakeTenantStore.CreateSample());
        var sut = CreateSut(inner, out var invalidator, out var l1);
        var l2 = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        var options = Options.Create(new MultiTenancyOptions());

        for (var request = 0; request < 100; request++)
        {
            _ = new CachedTenantStore(
                inner, l1, l2, invalidator, options, NullLogger<CachedTenantStore>.Instance);
        }

        invalidator.SubscriberCount.Should().Be(1, "only the singleton listener subscribes, never the per-scope store");
        sut.Should().NotBeAssignableTo<IDisposable>(
            "a scoped decorator must not own disposal of the shared invalidator");
    }
}
