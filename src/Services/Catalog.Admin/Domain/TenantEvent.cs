namespace Catalog.Admin.Domain;

/// <summary>
/// Append-only audit log of significant lifecycle events for a tenant
/// (created, suspended, plan changed, ...).
/// </summary>
public sealed class TenantEvent
{
    public long Id { get; set; }

    public Guid TenantId { get; set; }

    public required string EventType { get; set; }

    /// <summary>Arbitrary JSON payload describing the event.</summary>
    public required string Payload { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public Tenant Tenant { get; set; } = null!;
}
