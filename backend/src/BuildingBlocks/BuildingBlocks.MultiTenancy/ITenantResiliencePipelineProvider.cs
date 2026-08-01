using Polly;
using Polly.CircuitBreaker;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Provides a Polly resilience pipeline (circuit breaker + timeout) scoped to a
/// single tenant. Each tenant gets its own circuit: if one tenant's database is
/// down and its circuit opens, requests for that tenant fail fast (microseconds,
/// no network round-trip) while every other tenant is completely unaffected -
/// see SDD section 6. This is what turns the connection-pool bulkhead
/// (PooledTenantDataSourceProvider) into full isolation of failure, not just
/// resource contention.
/// </summary>
public interface ITenantResiliencePipelineProvider
{
    ResiliencePipeline GetFor(TenantId tenantId);
}

/// <summary>
/// Default implementation: one ResiliencePipeline per tenant, cached in a
/// ConcurrentDictionary (mirrors PooledTenantDataSourceProvider's per-tenant
/// caching pattern). Circuit breaker opens after repeated failures and stays
/// open for a cooldown period; a connection timeout bounds how long a single
/// attempt can take before Polly treats it as a failure.
/// </summary>
public sealed class TenantResiliencePipelineProvider : ITenantResiliencePipelineProvider
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<TenantId, ResiliencePipeline> _pipelines = new();
    private readonly ITenantCircuitStateTracker _circuitStateTracker;

    public TenantResiliencePipelineProvider(ITenantCircuitStateTracker circuitStateTracker)
    {
        _circuitStateTracker = circuitStateTracker;
    }

    public ResiliencePipeline GetFor(TenantId tenantId) =>
        _pipelines.GetOrAdd(tenantId, id => BuildPipeline(id, _circuitStateTracker));

    private static ResiliencePipeline BuildPipeline(TenantId tenantId, ITenantCircuitStateTracker circuitStateTracker) =>
        new ResiliencePipelineBuilder()
            .AddTimeout(TimeSpan.FromSeconds(3)) // matches the aggressive connection timeout in PooledTenantDataSourceProvider
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                FailureRatio = 0.5,
                MinimumThroughput = 4,
                SamplingDuration = TimeSpan.FromSeconds(30),
                BreakDuration = TimeSpan.FromSeconds(15),
                OnOpened = _ =>
                {
                    circuitStateTracker.SetState(tenantId, TenantCircuitState.Open);
                    return default;
                },
                OnClosed = _ =>
                {
                    circuitStateTracker.SetState(tenantId, TenantCircuitState.Closed);
                    return default;
                },
                OnHalfOpened = _ =>
                {
                    circuitStateTracker.SetState(tenantId, TenantCircuitState.HalfOpen);
                    return default;
                },
            })
            .Build();
}
