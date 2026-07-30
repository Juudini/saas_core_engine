namespace SaaS.CoreEngine.Api.Domain;

/// <summary>
/// A sellable product/service catalog entry. Prices here are the current price;
/// invoice line items snapshot the price/tax rate/description at the time of
/// billing so changing a product later never rewrites historical invoices -
/// see SDD section 5.2.
/// </summary>
public sealed class Product
{
    public Guid Id { get; set; }

    public required string Sku { get; set; }

    public required string Name { get; set; }

    /// <summary>Always numeric, never floating point - a rounding error here is an accounting defect, not an imprecision.</summary>
    public decimal UnitPrice { get; set; }

    /// <summary>ISO-4217 currency code, e.g. "USD".</summary>
    public required string Currency { get; set; }

    /// <summary>Fractional tax rate, e.g. 0.21 for 21%.</summary>
    public decimal TaxRate { get; set; }

    public bool IsActive { get; set; } = true;
}
