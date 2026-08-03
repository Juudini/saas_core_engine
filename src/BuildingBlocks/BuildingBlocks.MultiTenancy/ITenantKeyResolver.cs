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
        tenantKey = string.Empty;

        if (!context.Request.Headers.TryGetValue(_options.HeaderName, out var values) || values.Count == 0)
        {
            return false;
        }

        // A repeated header must not resolve. StringValues.ToString() joins the
        // values with commas, so "X-Tenant-Id: acme" plus "X-Tenant-Id: globex"
        // produced the key "acme,globex" - which then failed validation with a
        // confusing error instead of being recognized as header smuggling.
        // Returning false here surfaces it as the 400 it is.
        if (values.Count > 1)
        {
            return false;
        }

        var value = values[0];
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        tenantKey = value.Trim();
        return true;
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
/// Tries each configured resolver in order (header first, then subdomain).
///
/// If two resolvers both produce a key and they DISAGREE, resolution fails
/// rather than silently preferring the header. Two sources naming different
/// tenants in one request is either a misconfigured client or someone probing
/// for a source-precedence bug; answering 400 makes the ambiguity visible
/// instead of resolving it by accident of ordering.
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
        string? resolved = null;

        foreach (var resolver in _chain)
        {
            if (!resolver.TryResolve(context, out var candidate))
            {
                continue;
            }

            if (resolved is null)
            {
                resolved = candidate;
            }
            else if (!string.Equals(resolved, candidate, StringComparison.OrdinalIgnoreCase))
            {
                tenantKey = string.Empty;
                return false;
            }
        }

        tenantKey = resolved ?? string.Empty;
        return resolved is not null;
    }
}
