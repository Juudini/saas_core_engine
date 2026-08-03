using BuildingBlocks.MultiTenancy;
using Catalog.Admin;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using SaaS.CoreEngine.Api.Auth;

namespace SaaS.CoreEngine.Api.Controllers;

/// <summary>
/// Operator-only tenant lifecycle API. These are the operations the README used
/// to describe as manual SQL - doing them by hand skipped cache invalidation, so
/// a suspended tenant kept being served by every API instance until its cache
/// entry expired. Going through this controller writes the catalog row, appends
/// the tenant_events audit entry, and invalidates the fleet in one step.
///
/// Exempt from tenant resolution (it operates ON tenants rather than within one)
/// and gated by the SaasOperator policy.
/// </summary>
[ApiController]
[Route("api/admin/tenants")]
[Authorize(Policy = AuthorizationPolicies.SaasOperator)]
public sealed class TenantAdminController : ControllerBase
{
    private readonly TenantLifecycleService _lifecycle;

    public TenantAdminController(TenantLifecycleService lifecycle)
    {
        _lifecycle = lifecycle;
    }

    public sealed record SuspendTenantRequest(string? Reason);

    public sealed record ChangePlanRequest(string PlanCode);

    public sealed record RotateDatabaseRequest(string? DbHost, int? DbPort, string? DbName, string? CredentialRef);

    [HttpGet("{tenantKey}")]
    public async Task<IActionResult> Get(string tenantKey, CancellationToken cancellationToken)
    {
        var tenant = await _lifecycle.FindAsync(tenantKey, cancellationToken);
        return tenant is null ? NotFound() : Ok(Describe(tenant));
    }

    [HttpPost("{tenantKey}/suspend")]
    public async Task<IActionResult> Suspend(string tenantKey, SuspendTenantRequest request, CancellationToken cancellationToken)
    {
        var tenant = await _lifecycle.SuspendAsync(tenantKey, request.Reason, cancellationToken);
        return tenant is null ? NotFound() : Ok(Describe(tenant));
    }

    [HttpPost("{tenantKey}/reactivate")]
    public async Task<IActionResult> Reactivate(string tenantKey, CancellationToken cancellationToken)
    {
        var tenant = await _lifecycle.ReactivateAsync(tenantKey, cancellationToken);
        return tenant is null ? NotFound() : Ok(Describe(tenant));
    }

    [HttpPost("{tenantKey}/archive")]
    public async Task<IActionResult> Archive(string tenantKey, SuspendTenantRequest request, CancellationToken cancellationToken)
    {
        var tenant = await _lifecycle.ArchiveAsync(tenantKey, request.Reason, cancellationToken);
        return tenant is null ? NotFound() : Ok(Describe(tenant));
    }

    [HttpPost("{tenantKey}/plan")]
    public async Task<IActionResult> ChangePlan(string tenantKey, ChangePlanRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.PlanCode))
        {
            return this.Problem(StatusCodes.Status400BadRequest, "planCode is required.");
        }

        // Deliberately narrow: catching every InvalidOperationException here
        // would relay unrelated internal failures (DI, EF state) to the operator
        // as a 400 carrying a raw exception message.
        var tenant = await _lifecycle.FindAsync(tenantKey, cancellationToken);
        if (tenant is null)
        {
            return NotFound();
        }

        if (!await _lifecycle.PlanExistsAsync(request.PlanCode, cancellationToken))
        {
            return this.Problem(StatusCodes.Status400BadRequest, $"No plan found with code '{request.PlanCode}'.");
        }

        var updated = await _lifecycle.ChangePlanAsync(tenantKey, request.PlanCode, cancellationToken);
        return updated is null ? NotFound() : Ok(Describe(updated));
    }

    /// <summary>
    /// Repoints a tenant at new database coordinates or credentials and drops
    /// its pooled data source so the next request uses them.
    /// </summary>
    [HttpPost("{tenantKey}/rotate-database")]
    public async Task<IActionResult> RotateDatabase(string tenantKey, RotateDatabaseRequest request, CancellationToken cancellationToken)
    {
        try
        {
            var tenant = await _lifecycle.RotateDatabaseAsync(
                tenantKey, request.DbHost, request.DbPort, request.DbName, request.CredentialRef, cancellationToken);

            return tenant is null ? NotFound() : Ok(Describe(tenant));
        }
        catch (InvalidTenantDatabaseDescriptorException ex)
        {
            // Coordinates the connection layer would refuse. Rejecting them here
            // is what keeps a rotation from answering 200 and then breaking every
            // request for the tenant; the specific exception type means unrelated
            // internal faults are not reported to the operator as a 400.
            return this.Problem(StatusCodes.Status400BadRequest, ex.Message);
        }
    }

    private static object Describe(Catalog.Admin.Domain.Tenant tenant) => new
    {
        tenantKey = tenant.Key,
        name = tenant.Name,
        status = tenant.Status.ToString(),
        planCode = tenant.Plan.Code,
        database = new { host = tenant.DbHost, port = tenant.DbPort, name = tenant.DbName, credentialRef = tenant.CredentialRef },
        updatedAt = tenant.UpdatedAt,
        suspendedAt = tenant.SuspendedAt,
    };
}
