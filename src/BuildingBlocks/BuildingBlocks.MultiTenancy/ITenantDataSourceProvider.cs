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

    /// <summary>
    /// Disposes data sources for tenants not seen within <paramref name="idleFor"/>,
    /// returning how many were released. Called by TenantDataSourceReaper; exposed
    /// on the interface so hosts can trigger a sweep themselves.
    /// </summary>
    int EvictIdle(TimeSpan idleFor);

    /// <summary>Number of tenants currently holding a cached data source.</summary>
    int ActiveTenantCount { get; }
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
///
/// The per-tenant bound is only half a bulkhead. MaxPoolSizePerTenant caps each
/// tenant, but nothing caps their SUM: at 20 connections and a few hundred
/// tenants, the process can demand more connections than the Postgres cluster
/// allows (max_connections is typically 100-500), and the tenant that trips that
/// ceiling takes down every tenant on the cluster. MaxTotalPoolSize is the
/// aggregate budget; TenantDataSourceReaper returns capacity from tenants that
/// have gone quiet, which is also what stops the cache growing forever in a
/// long-lived process serving a large or churning tenant set.
/// </summary>
public sealed class PooledTenantDataSourceProvider : ITenantDataSourceProvider, IDisposable
{
    private sealed record Entry(TenantDatabaseDescriptor Descriptor, Lazy<NpgsqlDataSource> Source)
    {
        /// <summary>Ticks (UTC) of the last Get for this tenant, for idle eviction.</summary>
        public long LastUsedTicks = DateTime.UtcNow.Ticks;
    }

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

    public int ActiveTenantCount => _sources.Count;

    public NpgsqlDataSource Get(TenantInfo tenant)
    {
        while (true)
        {
            var entry = _sources.GetOrAdd(tenant.Id, _ => CreateEntry(tenant));
            Interlocked.Exchange(ref entry.LastUsedTicks, DateTime.UtcNow.Ticks);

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

    public int EvictIdle(TimeSpan idleFor)
    {
        var cutoff = DateTime.UtcNow.Ticks - idleFor.Ticks;
        var released = 0;

        foreach (var (tenantId, entry) in _sources)
        {
            if (Interlocked.Read(ref entry.LastUsedTicks) > cutoff)
            {
                continue;
            }

            // Re-check under TryRemove's atomicity: a request may have touched
            // this tenant between the read above and here, in which case the
            // entry we remove is the one we inspected and putting it back would
            // be wrong - so only remove when it is still the same instance.
            if (_sources.TryRemove(new KeyValuePair<TenantId, Entry>(tenantId, entry)))
            {
                DisposeEntry(entry);
                released++;
            }
        }

        return released;
    }

    public void Evict(TenantId tenantId)
    {
        if (_sources.TryRemove(tenantId, out var entry))
        {
            DisposeEntry(entry);
        }
    }

    private Entry CreateEntry(TenantInfo tenant)
    {
        // Checked before construction so the aggregate ceiling is enforced at the
        // moment a NEW tenant would claim capacity. Exceeding it is a
        // provisioning error, not a per-request failure: the fix is to raise
        // MaxTotalPoolSize (and the cluster's max_connections), shorten
        // DataSourceIdleTimeout, or shard tenants across more instances.
        if (_options.MaxTotalPoolSize > 0)
        {
            var projected = (_sources.Count + 1) * _options.MaxPoolSizePerTenant;
            if (projected > _options.MaxTotalPoolSize && !_sources.ContainsKey(tenant.Id))
            {
                throw new TenantConnectionBudgetExceededException(
                    tenant.Id, _sources.Count, _options.MaxPoolSizePerTenant, _options.MaxTotalPoolSize);
            }
        }

        return new Entry(tenant.Database, new Lazy<NpgsqlDataSource>(
            () => BuildDataSource(tenant),
            LazyThreadSafetyMode.ExecutionAndPublication));
    }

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
