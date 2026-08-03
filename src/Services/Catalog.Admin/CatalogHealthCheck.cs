using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Catalog.Admin;

/// <summary>
/// Readiness check for the central catalog database. Part of /health/ready -
/// if the catalog is unreachable, the whole service cannot resolve any tenant,
/// so it is correct for this to affect readiness (unlike individual tenant
/// databases, which must never gate readiness - see SDD section 6).
/// </summary>
public sealed class CatalogHealthCheck : IHealthCheck
{
    private readonly Infrastructure.CatalogDbContext _db;

    public CatalogHealthCheck(Infrastructure.CatalogDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Bounds how long the probe itself may take. A readiness check that hangs
    /// as long as the connection timeout allows is indistinguishable, to the
    /// load balancer, from one that never answers.
    /// </summary>
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(2);

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(ProbeTimeout);

        try
        {
            var canConnect = await _db.Database.CanConnectAsync(timeout.Token);
            return canConnect
                ? HealthCheckResult.Healthy("Catalog database is reachable.")
                : HealthCheckResult.Unhealthy("Catalog database did not respond to a connectivity check.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return HealthCheckResult.Unhealthy(
                $"Catalog database did not respond within {ProbeTimeout.TotalSeconds:0}s.");
        }
        catch (Exception ex)
        {
            return HealthCheckResult.Unhealthy("Catalog database is unreachable.", ex);
        }
    }
}
