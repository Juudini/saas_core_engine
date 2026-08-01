namespace Catalog.Admin.Domain;

public enum MigrationOutcome
{
    Applied = 0,
    Failed = 1,
    Skipped = 2,
}

/// <summary>
/// Audit trail of migration attempts per tenant, written by Tools.DbMigrator.
/// Without this table, "which tenants were left half-migrated?" has no answer.
/// </summary>
public sealed class TenantMigrationHistory
{
    public long Id { get; set; }

    public Guid TenantId { get; set; }

    public required string MigrationId { get; set; }

    public MigrationOutcome Outcome { get; set; }

    public int DurationMs { get; set; }

    public string? ErrorMessage { get; set; }

    public DateTimeOffset AppliedAt { get; set; }

    public Tenant Tenant { get; set; } = null!;
}
