using BuildingBlocks.MultiTenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SaaS.CoreEngine.Api.Auth;
using SaaS.CoreEngine.Api.Infrastructure;

namespace SaaS.CoreEngine.Api.Controllers;

/// <summary>
/// Diagnostic endpoints for manually/automatically verifying tenant resolution.
/// Not part of the public business API surface.
///
/// "db" reports the physical database name behind the request - deliberate
/// infrastructure disclosure, useful when proving isolation, unhelpful to hand
/// to every authenticated caller in production. It is therefore gated on the
/// SaasOperator policy outside Development; "whoami" only echoes the caller's
/// own tenant and stays open to any authenticated caller.
/// </summary>
[ApiController]
[Route("api/_diagnostics")]
[Authorize]
public sealed class DiagnosticsController : ControllerBase
{
    private readonly ICurrentTenantContext _tenantContext;
    private readonly BillingDbContext _tenantDb;
    private readonly IWebHostEnvironment _environment;
    private readonly IAuthorizationService _authorization;

    public DiagnosticsController(
        ICurrentTenantContext tenantContext,
        BillingDbContext tenantDb,
        IWebHostEnvironment environment,
        IAuthorizationService authorization)
    {
        _tenantContext = tenantContext;
        _tenantDb = tenantDb;
        _environment = environment;
        _authorization = authorization;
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
        if (!_environment.IsDevelopment())
        {
            var operatorCheck = await _authorization.AuthorizeAsync(User, AuthorizationPolicies.SaasOperator);
            if (!operatorCheck.Succeeded)
            {
                return Forbid();
            }
        }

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

