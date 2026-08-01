namespace Catalog.Admin.Domain;

/// <summary>
/// A feature key that is enabled or disabled for a given <see cref="Plan"/>,
/// e.g. "invoices.export.pdf".
/// </summary>
public sealed class PlanFeature
{
    public int PlanId { get; set; }

    public required string FeatureKey { get; set; }

    public bool IsEnabled { get; set; } = true;

    public Plan Plan { get; set; } = null!;
}
