using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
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
/// Tries each configured resolver in order (header first, then subdomain) and
/// returns the first successful match.
///
/// When two sources both resolve and DISAGREE, the first still wins, but the
/// disagreement is logged: it is a misconfiguration worth seeing. Rejecting
/// outright is available via MultiTenancyOptions.RejectAmbiguousTenantSources,
/// and is off by default because it breaks a legitimate shape - an API served
/// at a fixed hostname (api.saas.com) that also has subdomain resolution
/// enabled, where every header-based request would be read as "api" disagreeing
/// with the header and rejected.
///
/// Preferring the first source is safe here because the header alone never
/// grants access: TenantResolverMiddleware still requires the JWT tenant claim
/// to match whatever key was resolved, so a caller who names a tenant they hold
/// no token for is rejected either way.
/// </summary>
public sealed class CompositeTenantKeyResolver : ITenantKeyResolver
{
    private readonly IReadOnlyList<ITenantKeyResolver> _chain;
    private readonly MultiTenancyOptions _options;
    private readonly ILogger<CompositeTenantKeyResolver>? _logger;

    public CompositeTenantKeyResolver(
        IEnumerable<ITenantKeyResolver> resolvers,
        IOptions<MultiTenancyOptions>? options = null,
        ILogger<CompositeTenantKeyResolver>? logger = null)
    {
        _chain = resolvers.ToList();
        _options = options?.Value ?? new MultiTenancyOptions();
        _logger = logger;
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
                continue;
            }

            if (string.Equals(resolved, candidate, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            _logger?.LogWarning(
                "Ambiguous tenant sources: using '{ResolvedTenantKey}' from the higher-precedence " +
                "source; {Resolver} resolved '{IgnoredTenantKey}'.",
                resolved,
                resolver.GetType().Name,
                candidate);

            if (_options.RejectAmbiguousTenantSources)
            {
                tenantKey = string.Empty;
                return false;
            }
        }

        tenantKey = resolved ?? string.Empty;
        return resolved is not null;
    }
}
