namespace BuildingBlocks.MultiTenancy;

public enum TenantCircuitState
{
    /// <summary>No failures observed yet, or the circuit has never been exercised.</summary>
    Closed,

    /// <summary>Failure threshold exceeded - requests fail fast without touching the database.</summary>
    Open,

    /// <summary>Cooldown elapsed, the next request is a trial to see if the database has recovered.</summary>
    HalfOpen,
}

/// <summary>
/// Tracks the last known circuit breaker state per tenant, updated via Polly's
/// OnOpened/OnClosed/OnHalfOpened callbacks in TenantResiliencePipelineProvider.
/// Exists purely for observability (see /health/tenants) - Polly v8 does not
/// expose circuit state through a public read API, so this is the supported way
/// to surface it.
/// </summary>
public interface ITenantCircuitStateTracker
{
    TenantCircuitState GetState(TenantId tenantId);

    void SetState(TenantId tenantId, TenantCircuitState state);
}

public sealed class TenantCircuitStateTracker : ITenantCircuitStateTracker
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<TenantId, TenantCircuitState> _states = new();

    public TenantCircuitState GetState(TenantId tenantId) =>
        _states.GetValueOrDefault(tenantId, TenantCircuitState.Closed);

    public void SetState(TenantId tenantId, TenantCircuitState state) =>
        _states[tenantId] = state;
}
