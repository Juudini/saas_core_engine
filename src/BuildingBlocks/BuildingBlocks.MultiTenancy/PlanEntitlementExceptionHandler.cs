using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Maps FeatureNotAvailableException and QuotaExceededException to the 403
/// ProblemDetails shape their doc comments have always advertised. Before this
/// handler existed, IFeatureFlagService.EnsureEnabled/EnsureWithinQuota were only
/// safe to call inside a controller that remembered to catch and translate - any
/// forgotten call site surfaced a 500 instead of the documented 403.
///
/// Register alongside TenantUnavailableExceptionHandler via
/// builder.Services.AddExceptionHandler&lt;PlanEntitlementExceptionHandler&gt;().
/// </summary>
public sealed class PlanEntitlementExceptionHandler : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        object? body = exception switch
        {
            FeatureNotAvailableException feature => new
            {
                type = "https://httpstatuses.io/403",
                title = "Feature not available on the current plan.",
                status = StatusCodes.Status403Forbidden,
                detail = $"Feature '{feature.FeatureKey}' requires a higher plan.",
                featureKey = feature.FeatureKey,
                requiredPlan = feature.RequiredPlan,
            },
            QuotaExceededException quota => new
            {
                type = "https://httpstatuses.io/403",
                title = "Plan quota exceeded.",
                status = StatusCodes.Status403Forbidden,
                detail = $"Quota '{quota.QuotaKey}' exceeded: {quota.CurrentUsage}/{quota.Limit} used.",
                quotaKey = quota.QuotaKey,
                limit = quota.Limit,
                currentUsage = quota.CurrentUsage,
            } as object,
            _ => null,
        };

        if (body is null)
        {
            return false;
        }

        httpContext.Response.StatusCode = StatusCodes.Status403Forbidden;
        httpContext.Response.ContentType = "application/problem+json";
        await httpContext.Response.WriteAsJsonAsync(body, cancellationToken);
        return true;
    }
}
