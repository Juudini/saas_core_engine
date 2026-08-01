using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using System.Data.Common;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// EF Core connection interceptor that routes every connection-open attempt
/// through the active tenant's Polly resilience pipeline (circuit breaker +
/// timeout). This is where PooledTenantDataSourceProvider's per-tenant
/// connection pool bulkhead becomes actual failure isolation: a tenant whose
/// database is down trips its own circuit and fails fast, without touching any
/// other tenant's requests or connections.
///
/// Also implements DbCommandInterceptor.CommandFailed: a pooled connection can
/// be already open when the database goes down, so the failure surfaces when a
/// *command* runs, not when the connection opens. Recording that failure here
/// feeds the same per-tenant circuit breaker, so repeated mid-query failures
/// still trip the circuit even though ConnectionOpeningAsync never saw them.
/// </summary>
public sealed class TenantResilienceConnectionInterceptor : DbConnectionInterceptor, IDbCommandInterceptor
{
    private readonly ITenantResiliencePipelineProvider _pipelineProvider;
    private readonly ICurrentTenantContext _tenantContext;

    public TenantResilienceConnectionInterceptor(
        ITenantResiliencePipelineProvider pipelineProvider,
        ICurrentTenantContext tenantContext)
    {
        _pipelineProvider = pipelineProvider;
        _tenantContext = tenantContext;
    }

    public override async ValueTask<InterceptionResult> ConnectionOpeningAsync(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result,
        CancellationToken cancellationToken = default)
    {
        if (!_tenantContext.TryGet(out var tenant))
        {
            // No active tenant (e.g. design-time tooling) - fall through to
            // default behavior rather than throwing from an interceptor.
            return await base.ConnectionOpeningAsync(connection, eventData, result, cancellationToken);
        }

        var pipeline = _pipelineProvider.GetFor(tenant.Id);

        try
        {
            await pipeline.ExecuteAsync(
                async ct => await connection.OpenAsync(ct),
                cancellationToken);
        }
        catch (Exception ex)
        {
            throw new TenantUnavailableException(tenant.Id, ex);
        }

        // The connection is already open at this point (opened inside the
        // pipeline above) - suppress EF Core's own default-behavior open.
        return InterceptionResult.Suppress();
    }

    public void CommandFailed(DbCommand command, CommandErrorEventData eventData)
    {
        RecordCommandFailure();
    }

    public Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        RecordCommandFailure();
        return Task.CompletedTask;
    }

    private void RecordCommandFailure()
    {
        if (!_tenantContext.TryGet(out var tenant))
        {
            return;
        }

        // Feed a synthetic failure through the tenant's pipeline so the circuit
        // breaker's failure count reflects mid-query failures too, not just
        // failures at connection-open time.
        var pipeline = _pipelineProvider.GetFor(tenant.Id);
        try
        {
            pipeline.Execute(() => throw new InvalidOperationException("Synthetic failure to update circuit breaker state."));
        }
        catch
        {
            // Expected - this call exists only to register the failure with Polly.
        }
    }
}

/// <summary>Registers TenantResilienceConnectionInterceptor as a scoped EF Core interceptor.</summary>
public static class ResilienceServiceCollectionExtensions
{
    public static IServiceCollection AddTenantResilience(this IServiceCollection services)
    {
        services.AddSingleton<ITenantCircuitStateTracker, TenantCircuitStateTracker>();
        services.AddSingleton<ITenantResiliencePipelineProvider, TenantResiliencePipelineProvider>();
        services.AddScoped<TenantResilienceConnectionInterceptor>();
        return services;
    }
}
