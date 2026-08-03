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
/// Also implements IDbCommandInterceptor.CommandFailed: a pooled connection can
/// be already open when the database goes down, so the failure surfaces when a
/// *command* runs, not when the connection opens. Commands are not executed
/// inside the pipeline; instead their failures are recorded into the same
/// per-tenant circuit breaker after the fact, so repeated mid-query failures
/// still trip the circuit even though ConnectionOpeningAsync never saw them.
/// Only failures that indicate the database is unreachable count
/// (TenantDatabaseFailureClassifier) - a constraint violation or bad SQL is
/// proof the database is up, and must never open the tenant's circuit.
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

    public override InterceptionResult ConnectionOpening(
        DbConnection connection,
        ConnectionEventData eventData,
        InterceptionResult result)
    {
        // Synchronous EF operations open connections through this overload, not
        // the async one - without it, sync paths would silently bypass the
        // timeout and circuit breaker entirely.
        if (!_tenantContext.TryGet(out var tenant))
        {
            return base.ConnectionOpening(connection, eventData, result);
        }

        var pipeline = _pipelineProvider.GetFor(tenant.Id);

        try
        {
            pipeline.Execute(() => connection.Open());
        }
        catch (Exception ex)
        {
            throw new TenantUnavailableException(tenant.Id, ex);
        }

        return InterceptionResult.Suppress();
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
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The caller (e.g. a disconnecting HTTP client) cancelled - that is
            // not a tenant outage, so surface it as the cancellation it is
            // instead of a misleading 503.
            throw;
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
        RecordCommandFailure(eventData.Exception);
    }

    public Task CommandFailedAsync(DbCommand command, CommandErrorEventData eventData, CancellationToken cancellationToken = default)
    {
        RecordCommandFailure(eventData.Exception);
        return Task.CompletedTask;
    }

    private void RecordCommandFailure(Exception exception)
    {
        if (!_tenantContext.TryGet(out var tenant))
        {
            return;
        }

        // Only unavailability counts. Feeding every command failure through the
        // breaker meant a handful of ordinary constraint violations (duplicate
        // TaxId inserts, FK-restricted deletes - user input, not outages) could
        // open the circuit and take the whole tenant offline for BreakDuration.
        if (!TenantDatabaseFailureClassifier.IsAvailabilityFailure(exception))
        {
            return;
        }

        // Feed a synthetic failure through the tenant's pipeline so the circuit
        // breaker's failure count reflects mid-query failures too, not just
        // failures at connection-open time.
        var pipeline = _pipelineProvider.GetFor(tenant.Id);
        try
        {
            pipeline.Execute(() => throw new InvalidOperationException("Synthetic failure to update circuit breaker state.", exception));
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
