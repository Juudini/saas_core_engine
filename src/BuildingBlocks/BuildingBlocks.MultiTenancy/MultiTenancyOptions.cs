namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Configuration for tenant resolution, caching, and connection pooling. Bound
/// from the "MultiTenancy" configuration section.
/// </summary>
public sealed class MultiTenancyOptions
{
    public const string SectionName = "MultiTenancy";

    /// <summary>HTTP header carrying the tenant key, e.g. "X-Tenant-Id".</summary>
    public string HeaderName { get; set; } = "X-Tenant-Id";

    /// <summary>When true, also attempts to resolve the tenant key from the request subdomain.</summary>
    public bool EnableSubdomainResolution { get; set; }

    /// <summary>Base domain used to strip the subdomain, e.g. "saas.com" for "acme.saas.com".</summary>
    public string? BaseDomain { get; set; }

    /// <summary>
    /// When true, a request whose header and subdomain name DIFFERENT tenants is
    /// rejected (400) instead of resolving to the higher-precedence source.
    ///
    /// Off by default because it breaks a legitimate shape: an API served at a
    /// fixed hostname with subdomain resolution also enabled reads every
    /// header-based request as that hostname disagreeing with the header. Turn
    /// it on when every tenant genuinely has its own subdomain. Either way the
    /// header alone grants nothing - the JWT tenant claim must still match the
    /// resolved key.
    /// </summary>
    public bool RejectAmbiguousTenantSources { get; set; }

    /// <summary>
    /// Request paths exempt from tenant resolution (health checks, OpenAPI, dev
    /// token issuance, and the operator admin API which acts ON tenants rather
    /// than within one). Exempt paths carry no tenant context, so anything
    /// listed here must carry its own authorization.
    /// </summary>
    public string[] ExemptPaths { get; set; } = ["/health", "/openapi", "/api/dev/token", "/api/admin"];

    /// <summary>
    /// When true, the resolver middleware requires the JWT's tenant_id claim to match
    /// the tenant resolved from the header/subdomain. A mismatch is rejected as 401.
    /// See SDD section 3 for why the header alone is not sufficient authorization.
    /// </summary>
    public bool RequireTenantClaimMatch { get; set; } = true;

    /// <summary>Claim type carrying the tenant identifier in the JWT.</summary>
    public string TenantClaimType { get; set; } = "tenant_id";

    /// <summary>
    /// Regex a normalized (trimmed, lowercased) tenant key must fully match before
    /// it is allowed to touch the store, the cache key space, or a log line.
    /// Rejected keys answer 400 without any backend work.
    /// </summary>
    public string TenantKeyPattern { get; set; } = "^[a-z0-9][a-z0-9_-]{0,63}$";

    /// <summary>
    /// Claim identifying a SaaS operator. Hosts use it to gate operator-facing,
    /// cross-tenant surfaces (the API's "SaasOperator" authorization policy
    /// guards /health/tenants with it). Acting on behalf of another tenant via
    /// this claim is still not implemented.
    /// </summary>
    public string OperatorClaimType { get; set; } = "saas_operator";

    public TimeSpan L1Ttl { get; set; } = TimeSpan.FromSeconds(60);

    public TimeSpan L2Ttl { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Upper bound on pooled connections per tenant - the bulkhead described in SDD section 6.</summary>
    public int MaxPoolSizePerTenant { get; set; } = 20;

    /// <summary>
    /// Aggregate ceiling on connections this process may commit across ALL
    /// tenants. MaxPoolSizePerTenant alone bounds each tenant but not their sum,
    /// so a few hundred tenants at 20 each can demand far more than a Postgres
    /// cluster's max_connections - and the tenant that hits that ceiling breaks
    /// every tenant on the cluster, which is exactly the cross-tenant failure
    /// the bulkhead exists to prevent.
    ///
    /// **Disabled (0) by default, deliberately.** A default ceiling silently
    /// caps how many tenants an instance can serve - at 400 with the default
    /// per-tenant size that is 20 tenants, and the 21st gets refused - which is
    /// a far worse failure than the one it guards against for anyone who never
    /// reads this option. Set it from your cluster's real max_connections
    /// (leaving headroom for the catalog, migrations and admin sessions) once
    /// you know your tenant-per-instance ratio, and pair it with
    /// DataSourceIdleTimeout so quiet tenants return capacity.
    /// </summary>
    public int MaxTotalPoolSize { get; set; }

    /// <summary>
    /// How long a tenant may go without a request before its pooled data source
    /// is disposed and its share of the connection budget returned. Also what
    /// stops the per-tenant caches growing for the lifetime of a long-running
    /// process. Set to TimeSpan.Zero to disable idle eviction.
    /// </summary>
    public TimeSpan DataSourceIdleTimeout { get; set; } = TimeSpan.FromMinutes(20);

    /// <summary>
    /// How long a retired data source (evicted, rotated, or reaped) is kept
    /// alive before disposal. Get() hands callers a raw NpgsqlDataSource that a
    /// request holds for the life of its DbContext, so disposing the instant it
    /// is unlinked would throw ObjectDisposedException inside unrelated
    /// in-flight work. Should comfortably exceed the longest request.
    /// </summary>
    public TimeSpan RetiredDataSourceGracePeriod { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>
    /// Npgsql connection-establishment timeout in seconds for every tenant data
    /// source. Kept aggressive by default: a slow connection failure is worse
    /// than a fast one - see SDD section 6.
    /// </summary>
    public int ConnectionTimeoutSeconds { get; set; } = 3;

    /// <summary>Per-tenant Polly pipeline settings (timeout + circuit breaker) - see SDD section 8.</summary>
    public TenantResilienceOptions Resilience { get; set; } = new();
}

/// <summary>
/// Tuning knobs for the per-tenant resilience pipeline. Defaults match the values
/// documented in SDD section 8; bind overrides under "MultiTenancy:Resilience".
/// </summary>
public sealed class TenantResilienceOptions
{
    /// <summary>Wall-clock bound on a single connection-open attempt.</summary>
    public TimeSpan AttemptTimeout { get; set; } = TimeSpan.FromSeconds(3);

    public double FailureRatio { get; set; } = 0.5;

    public int MinimumThroughput { get; set; } = 4;

    public TimeSpan SamplingDuration { get; set; } = TimeSpan.FromSeconds(30);

    public TimeSpan BreakDuration { get; set; } = TimeSpan.FromSeconds(15);
}
