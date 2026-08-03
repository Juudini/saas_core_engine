using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Maps tenant database failures to 503 Service Unavailable with a Retry-After
/// header, per SDD section 6: if one tenant's database is offline, only that
/// tenant's requests should fail - and they should fail with a status code that
/// tells the caller to retry later, not a generic 500.
///
/// Recognizes two failure shapes (both via TenantDatabaseFailureClassifier):
///  - TenantUnavailableException: thrown explicitly by
///    TenantResilienceConnectionInterceptor when opening a connection fails.
///  - Network-level Npgsql failures / timeouts / open circuits surfacing when an
///    already-open, pooled connection fails mid-query (e.g. the database went
///    down after the connection was established) - the interceptor only guards
///    the open, not every command, so these must be recognized here too rather
///    than surfacing as a bare 500.
///
/// Deliberately NOT recognized: PostgresException with a statement-level
/// SQLSTATE (constraint violation, bad SQL, ...). Those prove the database is
/// up; mapping them to 503+Retry-After invited clients to retry requests that
/// can never succeed.
///
/// Registered via app.UseExceptionHandler() before the tenant resolution/routing
/// pipeline.
/// </summary>
public sealed class TenantUnavailableExceptionHandler : IExceptionHandler
{
    private const int RetryAfterSeconds = 30;

    private readonly ILogger<TenantUnavailableExceptionHandler> _logger;

    public TenantUnavailableExceptionHandler(ILogger<TenantUnavailableExceptionHandler> logger)
    {
        _logger = logger;
    }

    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (!TenantDatabaseFailureClassifier.IsAvailabilityFailure(exception))
        {
            return false;
        }

        var tenantKey = httpContext.RequestServices
            .GetService<ICurrentTenantContext>()?
            .TryGet(out var tenant) == true ? tenant.Key : "unknown";

        _logger.LogError(
            exception,
            "Tenant '{TenantKey}' database is unavailable - returning 503 without affecting other tenants.",
            tenantKey);

        httpContext.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
        httpContext.Response.Headers.RetryAfter = RetryAfterSeconds.ToString();
        httpContext.Response.ContentType = "application/problem+json";

        await httpContext.Response.WriteAsJsonAsync(new
        {
            type = "https://httpstatuses.io/503",
            title = "Tenant database is temporarily unavailable.",
            status = StatusCodes.Status503ServiceUnavailable,
            detail = "This tenant's database could not be reached. Other tenants are unaffected. Please retry shortly.",
        }, cancellationToken);

        return true;
    }
}
