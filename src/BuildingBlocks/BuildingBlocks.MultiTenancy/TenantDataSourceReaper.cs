using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Periodically disposes data sources for tenants that have gone quiet.
///
/// Two problems this solves, both of which only appear in a long-lived process:
/// the per-tenant caches otherwise grow for the lifetime of the process (a
/// tenant seen once at 03:00 still holds an open pool at midnight), and a tenant
/// that has stopped sending traffic still occupies its share of the aggregate
/// connection budget, so a fleet with churn slowly starves itself.
///
/// Disposing an NpgsqlDataSource does not interrupt work in flight: connections
/// already handed out stay usable until returned, and a request arriving for an
/// evicted tenant simply builds a fresh source on its next Get.
/// </summary>
public sealed class TenantDataSourceReaper : BackgroundService
{
    private readonly ITenantDataSourceProvider _dataSources;
    private readonly MultiTenancyOptions _options;
    private readonly ILogger<TenantDataSourceReaper> _logger;
    private readonly TimeProvider _timeProvider;

    public TenantDataSourceReaper(
        ITenantDataSourceProvider dataSources,
        IOptions<MultiTenancyOptions> options,
        ILogger<TenantDataSourceReaper> logger,
        TimeProvider timeProvider)
    {
        _dataSources = dataSources;
        _options = options.Value;
        _logger = logger;
        _timeProvider = timeProvider;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var idleTimeout = _options.DataSourceIdleTimeout;
        if (idleTimeout <= TimeSpan.Zero)
        {
            _logger.LogDebug("Tenant data source reaping is disabled (DataSourceIdleTimeout <= 0).");
            return;
        }

        // Sweeping at a fraction of the timeout keeps the worst-case overshoot
        // bounded without polling tightly: a tenant is released somewhere
        // between idleTimeout and idleTimeout + interval after its last request.
        var interval = TimeSpan.FromTicks(Math.Max(idleTimeout.Ticks / 4, TimeSpan.FromMinutes(1).Ticks));
        using var timer = new PeriodicTimer(interval, _timeProvider);

        while (await SafeWaitAsync(timer, stoppingToken))
        {
            try
            {
                var released = _dataSources.EvictIdle(idleTimeout);
                if (released > 0)
                {
                    _logger.LogInformation(
                        "Released {ReleasedCount} idle tenant data source(s); {ActiveCount} tenant(s) still pooled.",
                        released,
                        _dataSources.ActiveTenantCount);
                }
            }
            catch (Exception ex)
            {
                // A failed sweep must never take the host down - the next tick
                // simply tries again.
                _logger.LogError(ex, "Tenant data source reaping failed; will retry on the next sweep.");
            }
        }
    }

    private static async Task<bool> SafeWaitAsync(PeriodicTimer timer, CancellationToken stoppingToken)
    {
        try
        {
            return await timer.WaitForNextTickAsync(stoppingToken);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }
}
