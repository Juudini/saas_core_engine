using SaaS.CoreEngine.Api.Domain;

namespace SaaS.CoreEngine.Api.Contracts;

public sealed record ProductDto(Guid Id, string Sku, string Name, decimal UnitPrice, string Currency, decimal TaxRate, bool IsActive)
{
    public static ProductDto FromDomain(Product product) => new(
        product.Id, product.Sku, product.Name, product.UnitPrice, product.Currency, product.TaxRate, product.IsActive
    );
}

public sealed record CreateProductRequest(string Sku, string Name, decimal UnitPrice, string Currency, decimal TaxRate);

public sealed record UpdateProductRequest(string Name, decimal UnitPrice, decimal TaxRate, bool IsActive);
