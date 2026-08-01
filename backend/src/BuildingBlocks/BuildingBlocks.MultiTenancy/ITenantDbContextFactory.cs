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
/// the same ITenantDataSourceProvider and naming convention as the Scoped
/// registration, so a context built here behaves identically to one resolved
/// during a request.
/// </summary>
public sealed class TenantDbContextFactory<TContext> : ITenantDbContextFactory<TContext>
    where TContext : DbContext
{
    private readonly ITenantDataSourceProvider _dataSourceProvider;
    private readonly Func<DbContextOptions<TContext>, TContext> _contextFactory;

    public TenantDbContextFactory(
        ITenantDataSourceProvider dataSourceProvider,
        Func<DbContextOptions<TContext>, TContext> contextFactory)
    {
        _dataSourceProvider = dataSourceProvider;
        _contextFactory = contextFactory;
    }

    public Task<TContext> CreateAsync(TenantInfo tenant, CancellationToken cancellationToken = default)
    {
        var dataSource = _dataSourceProvider.Get(tenant);

        var optionsBuilder = new DbContextOptionsBuilder<TContext>();
        optionsBuilder.UseNpgsql(dataSource, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory"));

        var context = _contextFactory(optionsBuilder.Options);
        return Task.FromResult(context);
    }
}
