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
///
/// Two correctness details of the cache itself:
///  - Entries hold a Lazy so concurrent first requests for the same tenant build
///    exactly one data source. A bare GetOrAdd(factory) can run the factory on
///    several threads and keep only one result - each loser would be a fully
///    constructed, never-disposed connection pool.
///  - Each entry remembers the TenantDatabaseDescriptor it was built from. When a
///    tenant's descriptor changes in the catalog (credential rotation, host or
///    database move) and its metadata cache entry expires or is invalidated, the
///    next request observes the new descriptor, atomically swaps in a fresh data
///    source, and disposes the stale one - without this, the first request's
///    coordinates were frozen per process lifetime and Evict had no caller.
/// </summary>
public sealed class PooledTenantDataSourceProvider : ITenantDataSourceProvider, IDisposable
{
    private sealed record Entry(TenantDatabaseDescriptor Descriptor, Lazy<NpgsqlDataSource> Source);

    private readonly System.Collections.Concurrent.ConcurrentDictionary<TenantId, Entry> _sources = new();
    private readonly ITenantCredentialProvider _credentialProvider;
    private readonly MultiTenancyOptions _options;

    public PooledTenantDataSourceProvider(
        ITenantCredentialProvider credentialProvider,
        Microsoft.Extensions.Options.IOptions<MultiTenancyOptions> options)
    {
        _credentialProvider = credentialProvider;
        _options = options.Value;
    }

    public NpgsqlDataSource Get(TenantInfo tenant)
    {
        while (true)
        {
            var entry = _sources.GetOrAdd(tenant.Id, _ => CreateEntry(tenant));

            if (entry.Descriptor == tenant.Database)
            {
                return entry.Source.Value;
            }

            var replacement = CreateEntry(tenant);
            if (_sources.TryUpdate(tenant.Id, replacement, entry))
            {
                DisposeEntry(entry);
            }
            // Whether this thread won the swap or another did, loop to read the
            // current winner rather than assuming ours went in.
        }
    }

    public void Evict(TenantId tenantId)
    {
        if (_sources.TryRemove(tenantId, out var entry))
        {
            DisposeEntry(entry);
        }
    }

    private Entry CreateEntry(TenantInfo tenant) =>
        new(tenant.Database, new Lazy<NpgsqlDataSource>(
            () => BuildDataSource(tenant),
            LazyThreadSafetyMode.ExecutionAndPublication));

    private static void DisposeEntry(Entry entry)
    {
        // If another thread is mid-creation, IsValueCreated is still false and the
        // freshly built source is simply left to the finalizer - a bounded,
        // extremely narrow race that beats forcing creation just to dispose.
        if (entry.Source.IsValueCreated)
        {
            entry.Source.Value.Dispose();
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
        foreach (var entry in _sources.Values)
        {
            DisposeEntry(entry);
        }
        _sources.Clear();
    }
}
