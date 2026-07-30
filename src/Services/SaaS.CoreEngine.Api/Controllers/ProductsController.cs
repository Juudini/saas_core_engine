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
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var products = await _db.Products.OrderBy(p => p.Name).ToListAsync(cancellationToken);
        return Ok(products.Select(ProductDto.FromDomain));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
    {
        var product = await _db.Products.FirstOrDefaultAsync(p => p.Id == id, cancellationToken);
        return product is null ? NotFound() : Ok(ProductDto.FromDomain(product));
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateProductRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Sku) || string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.Currency))
        {
            return BadRequest(new { error = "sku, name and currency are required." });
        }

        if (request.UnitPrice < 0 || request.TaxRate < 0)
        {
            return BadRequest(new { error = "unitPrice and taxRate must be non-negative." });
        }

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Sku = request.Sku,
            Name = request.Name,
            UnitPrice = request.UnitPrice,
            Currency = request.Currency,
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

        if (request.UnitPrice < 0 || request.TaxRate < 0)
        {
            return BadRequest(new { error = "unitPrice and taxRate must be non-negative." });
        }

        product.Name = request.Name;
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
