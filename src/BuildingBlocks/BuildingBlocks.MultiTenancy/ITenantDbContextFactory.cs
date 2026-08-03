using Microsoft.EntityFrameworkCore;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Constructs a tenant-scoped DbContext outside of an HTTP request scope (e.g.
/// Tools.DbMigrator, background jobs). Unlike the Scoped TenantDbContext
/// registration used inside requests, this factory takes an explicit TenantInfo
/// rather than reading it from ICurrentTenantContext, since there is no request
/// scope to read it from.
/// </summary>
public interface ITenantDbContextFactory<TContext> where TContext : DbContext
{
    Task<TContext> CreateAsync(TenantInfo tenant, CancellationToken cancellationToken = default);
}

/// <summary>
/// Default ITenantDbContextFactory implementation. Builds DbContextOptions using
/// the same ITenantDataSourceProvider AND the same resilience interceptor as the
/// Scoped registration, so a context built here really does behave identically
/// to one resolved during a request - including feeding the tenant's circuit
/// breaker. Because there is no ambient tenant off-request, the interceptor is
/// handed a StaticTenantContext over the explicitly passed tenant.
/// </summary>
public sealed class TenantDbContextFactory<TContext> : ITenantDbContextFactory<TContext>
    where TContext : DbContext
{
    private readonly ITenantDataSourceProvider _dataSourceProvider;
    private readonly ITenantResiliencePipelineProvider _pipelineProvider;
    private readonly Func<DbContextOptions<TContext>, TContext> _contextFactory;

    public TenantDbContextFactory(
        ITenantDataSourceProvider dataSourceProvider,
        ITenantResiliencePipelineProvider pipelineProvider,
        Func<DbContextOptions<TContext>, TContext> contextFactory)
    {
        _dataSourceProvider = dataSourceProvider;
        _pipelineProvider = pipelineProvider;
        _contextFactory = contextFactory;
    }

    public Task<TContext> CreateAsync(TenantInfo tenant, CancellationToken cancellationToken = default)
    {
        var dataSource = _dataSourceProvider.Get(tenant);

        var optionsBuilder = new DbContextOptionsBuilder<TContext>();
        optionsBuilder.UseNpgsql(dataSource, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory"));
        optionsBuilder.AddInterceptors(new TenantResilienceConnectionInterceptor(
            _pipelineProvider,
            new StaticTenantContext(tenant)));

        var context = _contextFactory(optionsBuilder.Options);
        return Task.FromResult(context);
    }
}
