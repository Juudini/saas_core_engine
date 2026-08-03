using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Registers the multi-tenancy building blocks: options, the resolver chain, the
/// scoped tenant context, and the caching decorator around whatever ITenantStore
/// the host application registers (typically Catalog.Admin's EfCoreTenantStore).
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Registers MultiTenancyOptions and the tenant resolution/context plumbing.
    /// Does NOT register an ITenantStore - the host must add one (e.g.
    /// services.AddScoped&lt;ITenantStore, EfCoreTenantStore&gt;()) before calling
    /// AddTenantCaching(), and an IDistributedCache + ITenantCacheInvalidator
    /// before calling AddTenantCaching() if caching is desired.
    /// </summary>
    public static IServiceCollection AddMultiTenancy(this IServiceCollection services, IConfiguration configuration)
    {
        services.Configure<MultiTenancyOptions>(configuration.GetSection(MultiTenancyOptions.SectionName));

        services.AddScoped<CurrentTenantContext>();
        services.AddScoped<ICurrentTenantContext>(sp => sp.GetRequiredService<CurrentTenantContext>());
        services.AddScoped<ITenantContextSetter>(sp => sp.GetRequiredService<CurrentTenantContext>());

        services.AddScoped<HeaderTenantKeyResolver>();
        services.AddScoped<SubdomainTenantKeyResolver>();
        services.AddScoped<ITenantKeyResolver>(sp => new CompositeTenantKeyResolver(
            new ITenantKeyResolver[]
            {
                sp.GetRequiredService<HeaderTenantKeyResolver>(),
                sp.GetRequiredService<SubdomainTenantKeyResolver>(),
            },
            sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<MultiTenancyOptions>>(),
            sp.GetService<Microsoft.Extensions.Logging.ILogger<CompositeTenantKeyResolver>>()));

        services.AddScoped<IFeatureFlagService, PlanFeatureFlagService>();

        // Overwritten by AddTenantCaching() when caching is configured; without
        // it, tenant-mutating code can still resolve ITenantCacheControl and get
        // a harmless no-op rather than having to branch on whether Redis exists.
        services.AddScoped<ITenantCacheControl, NullTenantCacheControl>();

        return services;
    }

    /// <summary>
    /// Wraps the currently registered ITenantStore with the three-layer cache and
    /// starts the singleton listener that receives cross-instance invalidations.
    /// Requires an IDistributedCache and ITenantCacheInvalidator to already be
    /// registered (e.g. via AddStackExchangeRedisCache + RedisTenantCacheInvalidator).
    /// Call this after registering the underlying store.
    /// </summary>
    public static IServiceCollection AddTenantCaching(this IServiceCollection services)
    {
        // The L1 layer hard-depends on IMemoryCache; registering it here (TryAdd
        // semantics inside AddMemoryCache) makes the building block self-sufficient
        // instead of relying on the host to remember it - see SDD section 9.4 for
        // the containerized-api incident this guards against.
        services.AddMemoryCache();
        services.Decorate<ITenantStore, CachedTenantStore>();
        services.AddHostedService<TenantCacheInvalidationListener>();

        // Gives tenant-mutating code (suspend, plan change, credential rotation)
        // a way to invalidate without depending on the concrete decorator.
        services.AddScoped<ITenantCacheControl>(sp =>
            sp.GetRequiredService<ITenantStore>() as ITenantCacheControl
            ?? new NullTenantCacheControl());
        return services;
    }

    /// <summary>
    /// Registers the dynamic DbContext plumbing: ITenantCredentialProvider,
    /// ITenantDataSourceProvider (Singleton, caches one NpgsqlDataSource per
    /// tenant), and a Scoped TContext whose connection is resolved from
    /// ICurrentTenantContext.Tenant at construction time. Also registers
    /// ITenantDbContextFactory&lt;TContext&gt; for use outside a request scope
    /// (Tools.DbMigrator, background jobs).
    ///
    /// Throws with an actionable message if resolved outside a request that has
    /// gone through TenantResolverMiddleware - see ICurrentTenantContext.Tenant.
    /// </summary>
    public static IServiceCollection AddTenantDbContext<TContext>(
        this IServiceCollection services,
        IConfiguration configuration)
        where TContext : DbContext
    {
        services.Configure<TenantCredentialOptions>(configuration.GetSection(TenantCredentialOptions.SectionName));
        services.AddSingleton<ITenantCredentialProvider, TenantCredentialProvider>();
        services.AddSingleton<ITenantDataSourceProvider, PooledTenantDataSourceProvider>();
        // Returns the connection budget (and bounds cache growth) for tenants
        // that have gone quiet. TryAdd keeps a second AddTenantDbContext<T> call
        // from starting a second reaper.
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddEnumerable(
            ServiceDescriptor.Singleton<IHostedService, TenantDataSourceReaper>());
        services.AddTenantResilience();

        services.AddDbContext<TContext>((sp, options) =>
        {
            var tenantContext = sp.GetRequiredService<ICurrentTenantContext>();
            if (!tenantContext.TryGet(out var tenant))
            {
                throw new InvalidOperationException(
                    $"{typeof(TContext).Name} was resolved outside a scope with an active tenant. " +
                    "Ensure TenantResolverMiddleware ran for this request, or use " +
                    $"ITenantDbContextFactory<{typeof(TContext).Name}> for background work outside a request.");
            }

            var dataSource = sp.GetRequiredService<ITenantDataSourceProvider>().Get(tenant);
            options.UseNpgsql(dataSource, npg => npg.MigrationsHistoryTable("__EFMigrationsHistory"));
            options.AddInterceptors(sp.GetRequiredService<TenantResilienceConnectionInterceptor>());
        });

        services.AddSingleton(typeof(ITenantDbContextFactory<TContext>), sp =>
        {
            var dataSourceProvider = sp.GetRequiredService<ITenantDataSourceProvider>();
            var pipelineProvider = sp.GetRequiredService<ITenantResiliencePipelineProvider>();

            // TContext must expose a public ctor taking DbContextOptions<TContext>
            // - the standard EF pattern, and the same shape AddDbContext requires.
            // Failing here with the reason beats a bare MissingMethodException at
            // first use, hours later, in a background job.
            if (typeof(TContext).GetConstructor([typeof(DbContextOptions<TContext>)]) is null)
            {
                throw new InvalidOperationException(
                    $"{typeof(TContext).Name} must declare a public constructor taking " +
                    $"DbContextOptions<{typeof(TContext).Name}> to be usable with " +
                    $"ITenantDbContextFactory<{typeof(TContext).Name}>.");
            }

            TContext ContextFactory(DbContextOptions<TContext> options) =>
                (TContext)Activator.CreateInstance(typeof(TContext), options)!;
            return new TenantDbContextFactory<TContext>(dataSourceProvider, pipelineProvider, ContextFactory);
        });

        return services;
    }

    private static void Decorate<TService, TDecorator>(this IServiceCollection services)
        where TService : class
        where TDecorator : class, TService
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(TService))
            ?? throw new InvalidOperationException($"No registration for {typeof(TService).Name} found to decorate.");

        services.Remove(descriptor);

        services.Add(ServiceDescriptor.Describe(
            typeof(TService),
            sp =>
            {
                // All three registration shapes must be handled. Only checking
                // factory-then-type threw a NullReferenceException for an
                // instance registration - the shape test hosts use most
                // (services.AddSingleton<ITenantStore>(fakeStore)), so enabling
                // caching in a test host crashed at first resolution.
                var inner = descriptor switch
                {
                    { ImplementationInstance: { } instance } => (TService)instance,
                    { ImplementationFactory: { } factory } => (TService)factory(sp),
                    { ImplementationType: { } type } => (TService)ActivatorUtilities.CreateInstance(sp, type),
                    _ => throw new InvalidOperationException(
                        $"Registration for {typeof(TService).Name} has no instance, factory, or implementation type to decorate."),
                };

                return ActivatorUtilities.CreateInstance<TDecorator>(sp, inner);
            },
            descriptor.Lifetime));
    }
}
