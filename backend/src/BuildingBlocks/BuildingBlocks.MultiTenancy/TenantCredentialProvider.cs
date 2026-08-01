using Microsoft.Extensions.Options;
using Npgsql;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Default ITenantCredentialProvider: looks up the username/password for a
/// descriptor's CredentialRef in TenantCredentialOptions, and rejects any host
/// not present in the configured allowlist before building the connection string.
/// </summary>
public sealed class TenantCredentialProvider : ITenantCredentialProvider
{
    private readonly TenantCredentialOptions _options;

    public TenantCredentialProvider(IOptions<TenantCredentialOptions> options)
    {
        _options = options.Value;
    }

    public NpgsqlConnectionStringBuilder Build(TenantDatabaseDescriptor descriptor)
    {
        if (!_options.AllowedHosts.Contains(descriptor.Host, StringComparer.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"Tenant database host '{descriptor.Host}' is not in the configured allowlist. " +
                "Refusing to build a connection string for it - this closes off connection-string " +
                "injection via a tampered or misconfigured catalog row.");
        }

        if (!_options.Credentials.TryGetValue(descriptor.CredentialRef, out var credential))
        {
            throw new InvalidOperationException(
                $"No credentials configured for CredentialRef '{descriptor.CredentialRef}'. " +
                "Add an entry under TenantCredentials:Credentials in configuration/secrets.");
        }

        return new NpgsqlConnectionStringBuilder
        {
            Host = descriptor.Host,
            Port = descriptor.Port,
            Database = descriptor.Database,
            Username = credential.Username,
            Password = credential.Password,
        };
    }
}
