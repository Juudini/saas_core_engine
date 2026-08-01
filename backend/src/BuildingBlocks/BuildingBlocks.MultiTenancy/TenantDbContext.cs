using Microsoft.EntityFrameworkCore;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// EF Core DbContext whose connection is resolved from the active tenant at
/// construction time via ITenantDataSourceProvider. Registered as Scoped so one
/// instance is built per HTTP request, using the tenant that
/// TenantResolverMiddleware populated on ICurrentTenantContext for that request.
///
/// Accepts the non-generic DbContextOptions rather than DbContextOptions&lt;TenantDbContext&gt;
/// so that domain-specific subclasses (e.g. BillingDbContext) can declare a
/// constructor taking DbContextOptions&lt;TDerived&gt; and forward it here - this is
/// the standard EF Core pattern for a DbContext base class meant to be extended,
/// since AddDbContext&lt;TContext&gt; always resolves DbContextOptions&lt;TContext&gt; for
/// whatever concrete TContext is registered.
///
/// Deliberately does NOT use a custom IModelCacheKeyFactory: every tenant shares
/// the exact same schema/model, so EF Core's default model cache (keyed by
/// DbContext type) is correct and desirable. A per-tenant model cache key would
/// force EF to rebuild the model for every tenant, which is the most common
/// mistake when copying generic multi-tenancy recipes - see SDD section 4-A.
/// </summary>
public class TenantDbContext : DbContext
{
    public TenantDbContext(DbContextOptions options) : base(options)
    {
    }
}
