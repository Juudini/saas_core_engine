namespace SaaS.CoreEngine.Api.Domain;

/// <summary>
/// A customer within a tenant's database. No TenantId column - isolation is
/// structural (Database per Tenant), not a query filter - see SDD section 2.
/// </summary>
public sealed class Customer
{
    public Guid Id { get; set; }

    public required string Name { get; set; }

    public required string TaxId { get; set; }

    public required string Email { get; set; }

    public string? AddressLine { get; set; }

    public string? City { get; set; }

    public string? CountryCode { get; set; }

    public bool IsActive { get; set; } = true;

    public DateTimeOffset CreatedAt { get; set; }

    public ICollection<Invoice> Invoices { get; set; } = new List<Invoice>();
}
