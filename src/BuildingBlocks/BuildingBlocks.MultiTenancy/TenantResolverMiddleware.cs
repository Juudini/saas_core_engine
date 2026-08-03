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
///  - Tenant key fails format validation                            -> 400 Bad Request
///  - JWT tenant_id claim absent or different from resolved key     -> 401 Unauthorized (+ warning log)
///  - Tenant key does not match any tenant in the store             -> 401 Unauthorized
///  - Tenant is Suspended or Archived                               -> 403 Forbidden
///  - Path is in MultiTenancyOptions.ExemptPaths                    -> bypassed entirely
///
/// Check order is deliberate: the claim comparison needs only the resolved key,
/// so it runs BEFORE the store lookup. An unauthenticated caller (or one probing
/// other tenants' keys) is rejected without ever reaching the catalog - and the
/// 401 bodies for "claim mismatch" and "unknown tenant" are identical, so the
/// response never doubles as a tenant-existence oracle.
/// </summary>
public sealed class TenantResolverMiddleware
{
    private readonly RequestDelegate _next;
    private readonly MultiTenancyOptions _options;
    private readonly System.Text.RegularExpressions.Regex _tenantKeyPattern;
    private readonly ILogger<TenantResolverMiddleware> _logger;

    public TenantResolverMiddleware(
        RequestDelegate next,
        IOptions<MultiTenancyOptions> options,
        ILogger<TenantResolverMiddleware> logger)
    {
        _next = next;
        _options = options.Value;
        _tenantKeyPattern = new System.Text.RegularExpressions.Regex(
            _options.TenantKeyPattern,
            System.Text.RegularExpressions.RegexOptions.Compiled | System.Text.RegularExpressions.RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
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

        // Validate the shape before the key touches the store, the cache key
        // space, or a log line - attacker-controlled input stops here.
        if (!_tenantKeyPattern.IsMatch(normalizedKey))
        {
            await WriteProblemAsync(context, StatusCodes.Status400BadRequest,
                "Invalid tenant key.",
                "The tenant key has an invalid format.");
            return;
        }

        if (_options.RequireTenantClaimMatch && !ClaimMatchesResolvedKey(context, normalizedKey))
        {
            // Only a token that carries a DIFFERENT tenant is a possible
            // impersonation attempt and warrants a warning. An absent claim is
            // just an unauthenticated request - logging those at Warning meant
            // every anonymous probe drowned out the signal this line exists for.
            var presentedTenant = context.User.FindFirst(_options.TenantClaimType)?.Value;
            if (!string.IsNullOrWhiteSpace(presentedTenant))
            {
                _logger.LogWarning(
                    "Tenant impersonation attempt: token for '{ClaimTenant}' used against tenant " +
                    "'{ResolvedKey}'. RemoteIp={RemoteIp}",
                    presentedTenant,
                    normalizedKey,
                    context.Connection.RemoteIpAddress);
            }
            else
            {
                _logger.LogDebug(
                    "Rejected request for tenant '{ResolvedKey}': no tenant claim on the request.",
                    normalizedKey);
            }

            await WriteUnresolvedTenantAsync(context);
            return;
        }

        var tenant = await tenantStore.FindByKeyAsync(normalizedKey, context.RequestAborted);

        if (tenant is null)
        {
            // Same body as the claim-mismatch rejection above, on purpose.
            await WriteUnresolvedTenantAsync(context);
            return;
        }

        if (!tenant.IsOperational())
        {
            await WriteProblemAsync(context, StatusCodes.Status403Forbidden,
                "Tenant is not active.",
                $"Tenant '{tenant.Key}' is currently {tenant.Status}.");
            return;
        }

        contextSetter.Set(tenant);
        await _next(context);
    }

    private bool ClaimMatchesResolvedKey(HttpContext context, string normalizedKey)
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

        return string.Equals(claimValue.Trim(), normalizedKey, StringComparison.OrdinalIgnoreCase);
    }

    private static Task WriteUnresolvedTenantAsync(HttpContext context)
    {
        // RFC 7235: a 401 carries a challenge naming the expected scheme.
        context.Response.Headers.WWWAuthenticate = "Bearer";
        return WriteProblemAsync(context, StatusCodes.Status401Unauthorized,
            "Tenant could not be resolved.",
            "The request's credentials do not grant access to the requested tenant.");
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
