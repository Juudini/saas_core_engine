using BuildingBlocks.MultiTenancy;

namespace SaaS.CoreEngine.IntegrationTests.Tenancy;

/// <summary>In-memory ITenantStore used to exercise TenantResolverMiddleware without a real catalog database.</summary>
internal sealed class FakeTenantStore : ITenantStore
{
    private readonly Dictionary<string, TenantInfo> _tenants = new();

    /// <summary>Total FindByKeyAsync calls - lets tests assert which rejections avoid the store entirely.</summary>
    public int FindByKeyCallCount { get; private set; }

    public FakeTenantStore Add(TenantInfo tenant)
    {
        _tenants[tenant.Key] = tenant;
        return this;
    }

    public Task<TenantInfo?> FindByKeyAsync(string key, CancellationToken cancellationToken = default)
    {
        FindByKeyCallCount++;
        return Task.FromResult(_tenants.GetValueOrDefault(key));
    }

    public Task<IReadOnlyList<TenantInfo>> ListAsync(TenantStatus? status = null, CancellationToken cancellationToken = default)
        => Task.FromResult<IReadOnlyList<TenantInfo>>(_tenants.Values.ToList());

    public static TenantInfo CreateSample(string key, TenantStatus status = TenantStatus.Active) => new()
    {
        Id = TenantId.From(Guid.NewGuid()),
        Key = key,
        Name = key,
        PlanCode = "starter",
        Status = status,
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
