using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using Microsoft.Extensions.DependencyInjection;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Authorization filter that rejects the request with 403 Forbidden (never 404 -
/// see SDD section 4) if the active tenant's plan does not include the given
/// feature. The response body includes a required_plan hint when one is
/// supplied, turning what could look like a bug into a visible upsell moment.
/// </summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class)]
public sealed class RequiresFeatureAttribute : Attribute, IAsyncAuthorizationFilter
{
    public string FeatureKey { get; }

    /// <summary>Optional plan code to surface in the 403 body, e.g. "pro".</summary>
    public string? RequiredPlan { get; init; }

    public RequiresFeatureAttribute(string featureKey)
    {
        FeatureKey = featureKey;
    }

    public Task OnAuthorizationAsync(AuthorizationFilterContext context)
    {
        var featureFlags = context.HttpContext.RequestServices.GetRequiredService<IFeatureFlagService>();

        if (!featureFlags.IsEnabled(FeatureKey))
        {
            context.Result = new ObjectResult(new
            {
                type = "https://httpstatuses.io/403",
                title = "Feature not available on the current plan.",
                status = StatusCodes.Status403Forbidden,
                detail = $"Feature '{FeatureKey}' requires a higher plan.",
                featureKey = FeatureKey,
                requiredPlan = RequiredPlan,
            })
            {
                StatusCode = StatusCodes.Status403Forbidden,
            };
        }

        return Task.CompletedTask;
    }
}
