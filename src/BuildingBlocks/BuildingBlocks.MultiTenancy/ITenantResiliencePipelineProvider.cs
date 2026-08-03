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
/// open for a cooldown period; a timeout bounds how long a single attempt can
/// take before Polly treats it as a failure.
///
/// Strategy order is load-bearing: the circuit breaker is added FIRST (making it
/// the outermost strategy) so that TimeoutRejectedException thrown by the inner
/// timeout passes through the breaker and counts as a failure. With the order
/// reversed, a tenant whose database black-holes connections (the classic
/// unreachable-host case, where only Polly's timeout ever fires) would never
/// trip its circuit and every request would eat the full attempt timeout.
/// </summary>
public sealed class TenantResiliencePipelineProvider : ITenantResiliencePipelineProvider
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<TenantId, ResiliencePipeline> _pipelines = new();
    private readonly ITenantCircuitStateTracker _circuitStateTracker;
    private readonly TenantResilienceOptions _options;

    public TenantResiliencePipelineProvider(
        ITenantCircuitStateTracker circuitStateTracker,
        Microsoft.Extensions.Options.IOptions<MultiTenancyOptions> options)
    {
        _circuitStateTracker = circuitStateTracker;
        _options = options.Value.Resilience;
    }

    public ResiliencePipeline GetFor(TenantId tenantId) =>
        _pipelines.GetOrAdd(tenantId, id => BuildPipeline(id, _circuitStateTracker, _options));

    private static ResiliencePipeline BuildPipeline(
        TenantId tenantId,
        ITenantCircuitStateTracker circuitStateTracker,
        TenantResilienceOptions options) =>
        new ResiliencePipelineBuilder()
            .AddCircuitBreaker(new CircuitBreakerStrategyOptions
            {
                FailureRatio = options.FailureRatio,
                MinimumThroughput = options.MinimumThroughput,
                SamplingDuration = options.SamplingDuration,
                BreakDuration = options.BreakDuration,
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
            .AddTimeout(options.AttemptTimeout)
            .Build();
}
