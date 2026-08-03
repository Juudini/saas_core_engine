using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SaaS.CoreEngine.Api.Contracts;
using SaaS.CoreEngine.Api.Domain;
using SaaS.CoreEngine.Api.Infrastructure;

namespace SaaS.CoreEngine.Api.Controllers;

[ApiController]
[Route("api/products")]
[Authorize]
public sealed class ProductsController : ControllerBase
{
    private readonly BillingDbContext _db;

    public ProductsController(BillingDbContext db)
    {
        _db = db;
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] PageRequest page, CancellationToken cancellationToken)
    {
        // ThenBy(Id) keeps paging stable: ordering by Name alone leaves ties in
        // an unspecified order, so a row can appear on two pages or on none.
        var query = _db.Products.AsNoTracking().OrderBy(p => p.Name).ThenBy(p => p.Id);
        var total = await query.CountAsync(cancellationToken);
        var products = await query.Skip(page.Skip).Take(page.Take).ToListAsync(cancellationToken);

        return Ok(PagedResponse.Create(products.Select(ProductDto.FromDomain).ToList(), total, page));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
    {
        var product = await _db.Products.AsNoTracking().FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        return product is null ? NotFound() : Ok(ProductDto.FromDomain(product));
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateProductRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Sku) || string.IsNullOrWhiteSpace(request.Name))
        {
            return this.Problem(StatusCodes.Status400BadRequest, "sku and name are required.");
        }

        if (!CurrencyCode.IsValid(request.Currency))
        {
            return this.Problem(StatusCodes.Status400BadRequest, "currency must be a 3-letter ISO 4217 code.");
        }

        if (request.Sku.Length > 64 || request.Name.Length > 256)
        {
            return this.Problem(StatusCodes.Status400BadRequest, "sku must be at most 64 and name at most 256 characters.");
        }

        if (request.UnitPrice < 0 || request.TaxRate < 0)
        {
            return this.Problem(StatusCodes.Status400BadRequest, "unitPrice and taxRate must be non-negative.");
        }

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Sku = request.Sku.Trim(),
            Name = request.Name.Trim(),
            UnitPrice = request.UnitPrice,
            Currency = request.Currency.ToUpperInvariant(),
            TaxRate = request.TaxRate,
            IsActive = true,
        };

        _db.Products.Add(product);
        await _db.SaveChangesAsync(cancellationToken);

        return CreatedAtAction(nameof(GetById), new { id = product.Id }, ProductDto.FromDomain(product));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, UpdateProductRequest request, CancellationToken cancellationToken)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (product is null)
        {
            return NotFound();
        }

        if (string.IsNullOrWhiteSpace(request.Name) || request.Name.Length > 256)
        {
            return this.Problem(StatusCodes.Status400BadRequest, "name is required and must be at most 256 characters.");
        }

        if (request.UnitPrice < 0 || request.TaxRate < 0)
        {
            return this.Problem(StatusCodes.Status400BadRequest, "unitPrice and taxRate must be non-negative.");
        }

        product.Name = request.Name.Trim();
        product.UnitPrice = request.UnitPrice;
        product.TaxRate = request.TaxRate;
        product.IsActive = request.IsActive;

        await _db.SaveChangesAsync(cancellationToken);
        return Ok(ProductDto.FromDomain(product));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        if (product is null)
        {
            return NotFound();
        }

        _db.Products.Remove(product);
        await _db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }
}
