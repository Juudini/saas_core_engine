namespace SaaS.CoreEngine.Api.Domain;

public enum InvoiceStatus
{
    Draft = 0,
    Issued = 1,
    Paid = 2,
    Void = 3,
}

/// <summary>
/// A customer invoice. Totals are stored (not computed on read) so a historical
/// invoice's amounts never drift if calculation logic changes later.
/// </summary>
public sealed class Invoice
{
    public Guid Id { get; set; }

    /// <summary>Sequential per-tenant invoice number. Uniqueness is trivial because each tenant's database is isolated - see SDD section 5.2.</summary>
    public required string Number { get; set; }

    public Guid CustomerId { get; set; }

    public DateOnly IssueDate { get; set; }

    public DateOnly DueDate { get; set; }

    public InvoiceStatus Status { get; set; } = InvoiceStatus.Draft;

    public required string Currency { get; set; }

    public decimal Subtotal { get; set; }

    public decimal TaxTotal { get; set; }

    public decimal Total { get; set; }

    public string? Notes { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public Customer Customer { get; set; } = null!;

    public ICollection<InvoiceLineItem> LineItems { get; set; } = new List<InvoiceLineItem>();
}
