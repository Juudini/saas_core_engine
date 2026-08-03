using Npgsql;

namespace BuildingBlocks.MultiTenancy;

/// <summary>
/// Assembles a tenant's connection string from configuration/secrets, keyed by
/// TenantDatabaseDescriptor.CredentialRef. Deliberately the only place credentials
/// are combined with host/port/database - the catalog never stores a full
/// connection string (see SDD section 4-C), so a compromised catalog row cannot
/// smuggle in connection-string injection (arbitrary Options=, a different Host,
/// etc.) because Host/Database here are validated against an allowlist before
/// NpgsqlConnectionStringBuilder ever sees them.
/// </summary>
public interface ITenantCredentialProvider
{
    NpgsqlConnectionStringBuilder Build(TenantDatabaseDescriptor descriptor);
}

/// <summary>
/// Configuration for resolving tenant database credentials. Bound from the
/// "TenantCredentials" configuration section.
/// </summary>
public sealed class TenantCredentialOptions
{
    public const string SectionName = "TenantCredentials";

    /// <summary>
    /// Maps a CredentialRef (e.g. "tenants-cluster") to the username/password pair
    /// to use when connecting. In production this section should be populated from
    /// a secret store (user secrets, environment variables, Key Vault, ...), never
    /// committed to source control.
    /// </summary>
    public Dictionary<string, CredentialEntry> Credentials { get; set; } = new();

    /// <summary>
    /// Hosts a tenant's TenantDatabaseDescriptor.Host is allowed to specify. Any
    /// value not in this list is rejected before a connection string is built,
    /// closing off a catalog row pointing at an unexpected host.
    ///
    /// Empty by default, and NOT "localhost": IConfiguration binds arrays by
    /// appending to whatever the property already holds, so a built-in default
    /// survives every attempt to configure it away - a production deployment
    /// listing only its real cluster would still silently accept "localhost".
    /// Configuration must state the allowlist explicitly; an empty one rejects
    /// every tenant with a message saying so.
    /// </summary>
    public string[] AllowedHosts { get; set; } = [];

    /// <summary>
    /// Regex a descriptor's Database name must fully match before a connection
    /// string is built - the same defense-in-depth as AllowedHosts, for the other
    /// catalog-sourced coordinate. The default admits conventional Postgres
    /// names (lowercase letters, digits, underscore, max identifier length) and
    /// rejects anything that could smuggle quoting or option syntax through a
    /// tampered catalog row.
    /// </summary>
    public string DatabaseNamePattern { get; set; } = "^[a-z0-9_]{1,63}$";

    public sealed class CredentialEntry
    {
        public required string Username { get; set; }

        public required string Password { get; set; }
    }
}
