namespace Catalog.Admin.Domain;

/// <summary>
/// A subscription plan offered to tenants (Starter, Pro, Enterprise, ...).
/// </summary>
public sealed class Plan
{
    public int Id { get; set; }

    /// <summary>Stable machine-readable identifier, e.g. "starter", "pro".</summary>
    public required string Code { get; set; }

    public required string Name { get; set; }

    public decimal MonthlyPrice { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public ICollection<PlanFeature> Features { get; set; } = new List<PlanFeature>();

    public ICollection<PlanQuota> Quotas { get; set; } = new List<PlanQuota>();

    public ICollection<Tenant> Tenants { get; set; } = new List<Tenant>();
}
