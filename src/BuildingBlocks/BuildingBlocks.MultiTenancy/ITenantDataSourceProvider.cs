using Npgsql;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Provides a pooled NpgsqlDataSource per tenant, cached across requests. Npgsql's
/// connection pool is keyed by connection string, so building a fresh connection
/// string per request would create a new pool every time and leak connections -
/// see SDD section 4-B. This provider is registered as a Singleton and is the
/// only place that constructs NpgsqlDataSource instances at runtime.
/// </summary>
public interface ITenantDataSourceProvider
{
    NpgsqlDataSource Get(TenantInfo tenant);

    /// <summary>Disposes and removes a tenant's cached data source, e.g. after a credential rotation.</summary>
    void Evict(TenantId tenantId);
}

/// <summary>
/// Caches one NpgsqlDataSource per tenant in a ConcurrentDictionary, with
/// MaxPoolSize bounded per tenant (MultiTenancyOptions.MaxPoolSizePerTenant,
/// default 20). This bound is the bulkhead described in SDD section 6: a tenant
/// whose database is slow or down exhausts only its own pool, never the process's.
/// </summary>
public sealed class PooledTenantDataSourceProvider : ITenantDataSourceProvider, IDisposable
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<TenantId, NpgsqlDataSource> _sources = new();
    private readonly ITenantCredentialProvider _credentialProvider;
    private readonly MultiTenancyOptions _options;

    public PooledTenantDataSourceProvider(
        ITenantCredentialProvider credentialProvider,
        Microsoft.Extensions.Options.IOptions<MultiTenancyOptions> options)
    {
        _credentialProvider = credentialProvider;
        _options = options.Value;
    }

    public NpgsqlDataSource Get(TenantInfo tenant) =>
        _sources.GetOrAdd(tenant.Id, _ => BuildDataSource(tenant));

    public void Evict(TenantId tenantId)
    {
        if (_sources.TryRemove(tenantId, out var dataSource))
        {
            dataSource.Dispose();
        }
    }

    private NpgsqlDataSource BuildDataSource(TenantInfo tenant)
    {
        var builder = _credentialProvider.Build(tenant.Database);
        builder.MaxPoolSize = _options.MaxPoolSizePerTenant;
        // Aggressive connection timeout by default - a slow failure is worse than
        // a fast one, see SDD section 6.
        builder.Timeout = _options.ConnectionTimeoutSeconds;

        return new NpgsqlDataSourceBuilder(builder.ConnectionString).Build();
    }

    public void Dispose()
    {
        foreach (var source in _sources.Values)
        {
            source.Dispose();
        }
        _sources.Clear();
    }
}
