using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Resolves the active tenant for the request and populates ICurrentTenantContext.
/// Must run after UseAuthentication() so HttpContext.User carries the JWT claims
/// needed for the header-vs-claim cross-check below - see SDD section 3 for why
/// this order is normative, not incidental.
///
/// Scoped dependencies (ITenantKeyResolver, ITenantStore, ITenantContextSetter)
/// are resolved per-request from HttpContext.RequestServices rather than injected
/// into the constructor: ASP.NET Core middleware is constructed once from the
/// root service provider, so a scoped constructor dependency would either throw
/// (with scope validation enabled) or silently capture the wrong scope.
///
/// Rejection matrix:
///  - No tenant key resolved (no header, no subdomain match)        -> 400 Bad Request
///  - Tenant key does not match any tenant in the store             -> 401 Unauthorized
///  - Tenant is Suspended or Archived                               -> 403 Forbidden
///  - JWT tenant_id claim present but different from resolved key   -> 401 Unauthorized (+ warning log)
///  - Path is in MultiTenancyOptions.ExemptPaths                    -> bypassed entirely
/// </summary>
public sealed class TenantResolverMiddleware
{
    private readonly RequestDelegate _next;
    private readonly MultiTenancyOptions _options;
    private readonly ILogger<TenantResolverMiddleware> _logger;

    public TenantResolverMiddleware(
        RequestDelegate next,
        IOptions<MultiTenancyOptions> options,
        ILogger<TenantResolverMiddleware> logger)
    {
        _next = next;
        _options = options.Value;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        if (IsExemptPath(context.Request.Path))
        {
            await _next(context);
            return;
        }

        var keyResolver = context.RequestServices.GetRequiredService<ITenantKeyResolver>();
        var tenantStore = context.RequestServices.GetRequiredService<ITenantStore>();
        var contextSetter = context.RequestServices.GetRequiredService<ITenantContextSetter>();

        if (!keyResolver.TryResolve(context, out var tenantKey))
        {
            await WriteProblemAsync(context, StatusCodes.Status400BadRequest,
                "Tenant key is required.",
                $"Provide the '{_options.HeaderName}' header or use a tenant subdomain.");
            return;
        }

        var normalizedKey = tenantKey.Trim().ToLowerInvariant();
        var tenant = await tenantStore.FindByKeyAsync(normalizedKey, context.RequestAborted);

        if (tenant is null)
        {
            await WriteProblemAsync(context, StatusCodes.Status401Unauthorized,
                "Unknown tenant.",
                "The specified tenant could not be resolved.");
            return;
        }

        if (!tenant.IsOperational())
        {
            await WriteProblemAsync(context, StatusCodes.Status403Forbidden,
                "Tenant is not active.",
                $"Tenant '{tenant.Key}' is currently {tenant.Status}.");
            return;
        }

        if (_options.RequireTenantClaimMatch && !ClaimMatchesResolvedTenant(context, tenant))
        {
            _logger.LogWarning(
                "Tenant impersonation attempt: header/subdomain resolved '{ResolvedKey}' but the JWT " +
                "tenant_id claim did not match. RemoteIp={RemoteIp}",
                tenant.Key,
                context.Connection.RemoteIpAddress);

            await WriteProblemAsync(context, StatusCodes.Status401Unauthorized,
                "Tenant claim mismatch.",
                "The authenticated token does not grant access to the requested tenant.");
            return;
        }

        contextSetter.Set(tenant);
        await _next(context);
    }

    private bool ClaimMatchesResolvedTenant(HttpContext context, TenantInfo tenant)
    {
        var claimValue = context.User.FindFirst(_options.TenantClaimType)?.Value;

        // No claim present at all means authentication didn't populate one - treat
        // as a mismatch rather than silently trusting the header alone. Callers
        // that legitimately have no tenant claim (e.g. the dev token issuer itself)
        // must be listed in ExemptPaths instead of relying on this check.
        if (string.IsNullOrWhiteSpace(claimValue))
        {
            return false;
        }

        return string.Equals(claimValue.Trim(), tenant.Key, StringComparison.OrdinalIgnoreCase);
    }

    private bool IsExemptPath(PathString path) =>
        _options.ExemptPaths.Any(exempt => path.StartsWithSegments(exempt, StringComparison.OrdinalIgnoreCase));

    private static async Task WriteProblemAsync(HttpContext context, int statusCode, string title, string detail)
    {
        context.Response.StatusCode = statusCode;
        context.Response.ContentType = "application/problem+json";
        await context.Response.WriteAsJsonAsync(new
        {
            type = $"https://httpstatuses.io/{statusCode}",
            title,
            status = statusCode,
            detail,
        });
    }
}

/// <summary>Extension for registering TenantResolverMiddleware in the pipeline.</summary>
public static class TenantResolverMiddlewareExtensions
{
    /// <summary>
    /// Adds tenant resolution to the pipeline. Must be called after UseAuthentication()
    /// and before UseAuthorization()/MapControllers() - see SDD section 3 for the
    /// normative pipeline order.
    /// </summary>
    public static IApplicationBuilder UseTenantResolution(this IApplicationBuilder app) =>
        app.UseMiddleware<TenantResolverMiddleware>();
}
