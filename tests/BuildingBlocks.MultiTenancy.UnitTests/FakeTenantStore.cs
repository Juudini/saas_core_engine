using BuildingBlocks.MultiTenancy;

namespace BuildingBlocks.MultiTenancy.UnitTests;

/// <summary>Simple counting fake standing in for the L3 catalog store.</summary>
internal sealed class FakeTenantStore : ITenantStore
{
    private int _findByKeyCallCount;
    private TimeSpan _lookupDelay = TimeSpan.Zero;

    /// <summary>Interlocked because concurrency tests call this from many threads at once.</summary>
    public int FindByKeyCallCount => Volatile.Read(ref _findByKeyCallCount);

    private readonly Dictionary<string, TenantInfo> _tenants = new();

    public FakeTenantStore Add(TenantInfo tenant)
    {
        _tenants[tenant.Key] = tenant;
        return this;
    }

    /// <summary>Makes the L3 read slow enough for concurrent callers to pile up behind it.</summary>
    public FakeTenantStore WithLookupDelay(TimeSpan delay)
    {
        _lookupDelay = delay;
        return this;
    }

    public async Task<TenantInfo?> FindByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        Interlocked.Increment(ref _findByKeyCallCount);

        if (_lookupDelay > TimeSpan.Zero)
        {
            await Task.Delay(_lookupDelay, cancellationToken);
        }

        return _tenants.GetValueOrDefault(key);
    }

    public Task<IReadOnlyList<TenantInfo>> ListAsync(TenantStatus? status = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TenantInfo>>(_tenants.Values.ToList());

    public static TenantInfo CreateSample(string key = "acme") => new()
    {
        Id = TenantId.From(Guid.NewGuid()),
        Key = key,
        Name = "Acme Corp",
        PlanCode = "starter",
        Status = TenantStatus.Active,
        Database = new TenantDatabaseDescriptor
        {
            Host = "localhost",
            Port = 5434,
            Database = $"tenant_{key}",
            CredentialRef = "tenants-cluster",
        },
        Features = new HashSet<string> { "invoices.read" },
        Quotas = new Dictionary<string, int> { ["invoices.per_month"] = 50 },
    };
}
