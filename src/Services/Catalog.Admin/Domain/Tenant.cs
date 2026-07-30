namespace Catalog.Admin.Domain;

/// <summary>
/// A tenant registered in the central catalog. Deliberately does NOT store a full
/// connection string: only host/port/database plus a credential reference. The
/// actual credentials are assembled by ITenantCredentialProvider from configuration
/// or a secret store, never read back from this table. See SDD section 4-C.
/// </summary>
public sealed class Tenant
{
    public Guid Id { get; set; }

    /// <summary>Slug used for header/subdomain resolution, e.g. "acme". Case-insensitive (citext).</summary>
    public required string Key { get; set; }

    public required string Name { get; set; }

    public int PlanId { get; set; }

    public TenantStatus Status { get; set; } = TenantStatus.Active;

    public required string DbHost { get; set; }

    public int DbPort { get; set; } = 5432;

    /// <summary>Unique per tenant - two tenants must never resolve to the same physical database.</summary>
    public required string DbName { get; set; }

    /// <summary>Opaque reference used by ITenantCredentialProvider to look up credentials, e.g. "tenants-cluster".</summary>
    public required string CredentialRef { get; set; }

    public string? SchemaVersion { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public DateTimeOffset? SuspendedAt { get; set; }

    public Plan Plan { get; set; } = null!;

    public ICollection<TenantMigrationHistory> MigrationHistory { get; set; } = new List<TenantMigrationHistory>();

    public ICollection<TenantEvent> Events { get; set; } = new List<TenantEvent>();
}
