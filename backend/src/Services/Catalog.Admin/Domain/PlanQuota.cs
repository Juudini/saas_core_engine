namespace Catalog.Admin.Domain;

/// <summary>
/// A numeric usage limit for a given <see cref="Plan"/>, e.g. "invoices.per_month".
/// </summary>
public sealed class PlanQuota
{
    public int PlanId { get; set; }

    public required string QuotaKey { get; set; }

    /// <summary>-1 means unlimited.</summary>
    public int LimitValue { get; set; }

    public Plan Plan { get; set; } = null!;
}
