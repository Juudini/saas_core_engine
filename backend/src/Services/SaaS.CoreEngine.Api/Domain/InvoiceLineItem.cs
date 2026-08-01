namespace SaaS.CoreEngine.Api.Domain;

/// <summary>
/// One line of an invoice. Description/UnitPrice/TaxRate are snapshots copied
/// from the referenced Product at the moment of billing - changing a product's
/// price later must never alter an already-issued invoice's history, which is a
/// legal requirement for billing systems, not just an optimization.
/// </summary>
public sealed class InvoiceLineItem
{
    public Guid Id { get; set; }

    public Guid InvoiceId { get; set; }

    public Guid ProductId { get; set; }

    /// <summary>Snapshot of Product.Name at billing time.</summary>
    public required string Description { get; set; }

    public decimal Quantity { get; set; }

    /// <summary>Snapshot of Product.UnitPrice at billing time.</summary>
    public decimal UnitPrice { get; set; }

    /// <summary>Snapshot of Product.TaxRate at billing time.</summary>
    public decimal TaxRate { get; set; }

    public decimal LineTotal { get; set; }

    public int SortOrder { get; set; }

    public Invoice Invoice { get; set; } = null!;

    public Product Product { get; set; } = null!;
}
