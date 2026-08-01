using SaaS.CoreEngine.Api.Domain;

namespace SaaS.CoreEngine.Api.Contracts;

public sealed record CustomerDto(Guid Id, string Name, string TaxId, string Email, string? AddressLine, string? City, string? CountryCode, bool IsActive)
{
    public static CustomerDto FromDomain(Customer customer) => new(
        customer.Id, customer.Name, customer.TaxId, customer.Email,
        customer.AddressLine, customer.City, customer.CountryCode, customer.IsActive
    );
}

public sealed record CreateCustomerRequest(string Name, string TaxId, string Email, string? AddressLine, string? City, string? CountryCode);

public sealed record UpdateCustomerRequest(string Name, string Email, string? AddressLine, string? City, string? CountryCode, bool IsActive);
