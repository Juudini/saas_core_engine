using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Resolves the tenant key from an HTTP request. Implementations are tried in
/// order by CompositeTenantKeyResolver until one succeeds.
/// </summary>
public interface ITenantKeyResolver
{
    bool TryResolve(HttpContext context, out string tenantKey);
}

/// <summary>Resolves the tenant key from the configured HTTP header (default: X-Tenant-Id).</summary>
public sealed class HeaderTenantKeyResolver : ITenantKeyResolver
{
    private readonly MultiTenancyOptions _options;

    public HeaderTenantKeyResolver(IOptions<MultiTenancyOptions> options)
    {
        _options = options.Value;
    }

    public bool TryResolve(HttpContext context, out string tenantKey)
    {
        if (context.Request.Headers.TryGetValue(_options.HeaderName, out var values) &&
            !string.IsNullOrWhiteSpace(values.ToString()))
        {
            tenantKey = values.ToString().Trim();
            return true;
        }

        tenantKey = string.Empty;
        return false;
    }
}

/// <summary>
/// Resolves the tenant key from the request subdomain, e.g. "acme" from
/// "acme.saas.com" when BaseDomain is configured as "saas.com". Only active when
/// MultiTenancyOptions.EnableSubdomainResolution is true.
/// </summary>
public sealed class SubdomainTenantKeyResolver : ITenantKeyResolver
{
    private readonly MultiTenancyOptions _options;

    public SubdomainTenantKeyResolver(IOptions<MultiTenancyOptions> options)
    {
        _options = options.Value;
    }

    public bool TryResolve(HttpContext context, out string tenantKey)
    {
        tenantKey = string.Empty;

        if (!_options.EnableSubdomainResolution || string.IsNullOrWhiteSpace(_options.BaseDomain))
        {
            return false;
        }

        var host = context.Request.Host.Host;
        var suffix = "." + _options.BaseDomain;

        if (!host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || host.Length <= suffix.Length)
        {
            return false;
        }

        tenantKey = host[..^suffix.Length];
        return !string.IsNullOrWhiteSpace(tenantKey);
    }
}

/// <summary>
/// Tries each configured resolver in order (header first, then subdomain) and
/// returns the first successful match.
/// </summary>
public sealed class CompositeTenantKeyResolver : ITenantKeyResolver
{
    private readonly IReadOnlyList<ITenantKeyResolver> _chain;

    public CompositeTenantKeyResolver(IEnumerable<ITenantKeyResolver> resolvers)
    {
        _chain = resolvers.ToList();
    }

    public bool TryResolve(HttpContext context, out string tenantKey)
    {
        foreach (var resolver in _chain)
        {
            if (resolver.TryResolve(context, out tenantKey))
            {
                return true;
            }
        }

        tenantKey = string.Empty;
        return false;
    }
}
