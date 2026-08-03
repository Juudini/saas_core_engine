using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Default ITenantCredentialProvider: looks up the username/password for a
/// descriptor's CredentialRef in TenantCredentialOptions, and rejects any host
/// not present in the configured allowlist (and any database name outside the
/// configured pattern) before building the connection string.
/// </summary>
public sealed class TenantCredentialProvider : ITenantCredentialProvider
{
    private readonly TenantCredentialOptions _options;
    private readonly Regex _databaseNamePattern;

    public TenantCredentialProvider(IOptions<TenantCredentialOptions> options)
    {
        _options = options.Value;
        _databaseNamePattern = new Regex(
            _options.DatabaseNamePattern,
            RegexOptions.Compiled | RegexOptions.CultureInvariant,
            TimeSpan.FromSeconds(1));
    }

    public NpgsqlConnectionStringBuilder Build(TenantDatabaseDescriptor descriptor)
    {
        if (_options.AllowedHosts.Length == 0)
        {
            throw new InvalidOperationException(
                "TenantCredentials:AllowedHosts is empty, so no tenant database host is permitted. " +
                "List the hosts of your tenant cluster(s) in configuration - this is required rather " +
                "than defaulted so a deployment cannot silently inherit a permitted host it never chose.");
        }

        // Resolved to the allowlist's own spelling, not the descriptor's. The
        // allowlist check is case-insensitive because DNS is, so passing the
        // descriptor's casing through would let one machine be referred to by
        // several spellings - and the catalog's (host, port, database) unique
        // index, the only structural guard against two tenants sharing a
        // physical database, would see those as different hosts.
        // string.Equals, not host.Equals: configuration binding can produce a
        // null element (a templated appsettings emitting an explicit null in the
        // array), and the instance call would throw NullReferenceException on it
        // instead of skipping a malformed entry.
        var canonicalHost = _options.AllowedHosts
            .FirstOrDefault(host => string.Equals(host, descriptor.Host, StringComparison.OrdinalIgnoreCase));

        if (canonicalHost is null)
        {
            throw new InvalidTenantDatabaseDescriptorException(
                $"Tenant database host '{descriptor.Host}' is not in the configured allowlist. " +
                "Refusing to build a connection string for it - this closes off connection-string " +
                "injection via a tampered or misconfigured catalog row.");
        }

        if (descriptor.Port is < 1 or > 65535)
        {
            throw new InvalidTenantDatabaseDescriptorException(
                $"Tenant database port {descriptor.Port} is outside the valid range 1-65535.");
        }

        if (!_databaseNamePattern.IsMatch(descriptor.Database))
        {
            throw new InvalidTenantDatabaseDescriptorException(
                $"Tenant database name '{descriptor.Database}' does not match the configured " +
                "TenantCredentials:DatabaseNamePattern. Refusing to build a connection string for it - " +
                "the database name is catalog-sourced and gets the same defense-in-depth as the host.");
        }

        if (!_options.Credentials.TryGetValue(descriptor.CredentialRef, out var credential))
        {
            throw new InvalidTenantDatabaseDescriptorException(
                $"No credentials configured for CredentialRef '{descriptor.CredentialRef}'. " +
                "Add an entry under TenantCredentials:Credentials in configuration/secrets.");
        }

        return new NpgsqlConnectionStringBuilder
        {
            Host = canonicalHost,
            Port = descriptor.Port,
            Database = descriptor.Database,
            Username = credential.Username,
            Password = credential.Password,
        };
    }
}
