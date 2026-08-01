using BuildingBlocks.MultiTenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SaaS.CoreEngine.Api.Infrastructure;

namespace SaaS.CoreEngine.Api.Controllers;

/// <summary>
/// Diagnostic endpoints for manually/automatically verifying tenant resolution.
/// Not part of the public business API surface.
/// </summary>
[ApiController]
[Route("api/_diagnostics")]
[Authorize]
public sealed class DiagnosticsController : ControllerBase
{
    private readonly ICurrentTenantContext _tenantContext;
    private readonly BillingDbContext _tenantDb;

    public DiagnosticsController(ICurrentTenantContext tenantContext, BillingDbContext tenantDb)
    {
        _tenantContext = tenantContext;
        _tenantDb = tenantDb;
    }

    /// <summary>Returns the tenant resolved for the current request - confirms the middleware populated the scope correctly.</summary>
    [HttpGet("whoami")]
    public IActionResult WhoAmI()
    {
        var tenant = _tenantContext.Tenant;
        return Ok(new
        {
            tenantKey = tenant.Key,
            tenantName = tenant.Name,
            planCode = tenant.PlanCode,
            status = tenant.Status.ToString(),
        });
    }

    /// <summary>
    /// Returns the physical database name TenantDbContext is actually connected to.
    /// </summary>
    [HttpGet("db")]
    public async Task<IActionResult> CurrentDatabase(CancellationToken cancellationToken)
    {
        var connection = _tenantDb.Database.GetDbConnection();
        await _tenantDb.Database.OpenConnectionAsync(cancellationToken);
        try
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT current_database()";
            var currentDatabase = (string)(await command.ExecuteScalarAsync(cancellationToken))!;

            return Ok(new
            {
                tenantKey = _tenantContext.Tenant.Key,
                currentDatabase,
            });
        }
        finally
        {
            await _tenantDb.Database.CloseConnectionAsync();
        }
    }
}

