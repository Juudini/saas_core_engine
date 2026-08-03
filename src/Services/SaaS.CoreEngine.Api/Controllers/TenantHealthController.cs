using BuildingBlocks.MultiTenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SaaS.CoreEngine.Api.Auth;

namespace SaaS.CoreEngine.Api.Controllers;

/// <summary>
/// Per-tenant observability endpoint - deliberately NOT part of /health/ready.
/// A single tenant's database being down must never take the whole service out
/// of the load balancer rotation (see SDD section 6), so this is exposed
/// separately for dashboards/alerting rather than as a readiness gate.
/// Reports each tenant's circuit breaker state as tracked by
/// ITenantCircuitStateTracker, without opening any new connections.
///
/// Operator-only: this response enumerates every tenant key and status - the
/// SaaS's entire customer list. It sits under the tenant-resolution-exempt
/// /health prefix, so the authorization policy is the ONLY thing between it
/// and the internet; it must never be [AllowAnonymous].
/// </summary>
[ApiController]
[Route("health/tenants")]
[Authorize(Policy = AuthorizationPolicies.SaasOperator)]
public sealed class TenantHealthController : ControllerBase
{
    private readonly ITenantStore _tenantStore;
    private readonly ITenantCircuitStateTracker _circuitStateTracker;

    public TenantHealthController(ITenantStore tenantStore, ITenantCircuitStateTracker circuitStateTracker)
    {
        _tenantStore = tenantStore;
        _circuitStateTracker = circuitStateTracker;
    }

    [HttpGet]
    public async Task<IActionResult> GetTenantHealth(CancellationToken cancellationToken)
    {
        var tenants = await _tenantStore.ListAsync(cancellationToken: cancellationToken);

        var report = tenants.Select(tenant => new
        {
            tenantKey = tenant.Key,
            tenantStatus = tenant.Status.ToString(),
            circuitState = _circuitStateTracker.GetState(tenant.Id).ToString(),
        });

        return Ok(report);
    }
}

