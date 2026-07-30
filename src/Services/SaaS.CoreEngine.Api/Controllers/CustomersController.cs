using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SaaS.CoreEngine.Api.Contracts;
using SaaS.CoreEngine.Api.Domain;
using SaaS.CoreEngine.Api.Infrastructure;

namespace SaaS.CoreEngine.Api.Controllers;

[ApiController]
[Route("api/customers")]
[Authorize]
public sealed class CustomersController : ControllerBase
{
    private readonly BillingDbContext _db;

    public CustomersController(BillingDbContext db)
    {
        _db = db;
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var customers = await _db.Customers.OrderBy(c => c.Name).ToListAsync(cancellationToken);
        return Ok(customers.Select(CustomerDto.FromDomain));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
    {
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        return customer is null ? NotFound() : Ok(CustomerDto.FromDomain(customer));
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateCustomerRequest request, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Name) || string.IsNullOrWhiteSpace(request.TaxId) || string.IsNullOrWhiteSpace(request.Email))
        {
            return BadRequest(new { error = "name, taxId and email are required." });
        }

        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Name = request.Name,
            TaxId = request.TaxId,
            Email = request.Email,
            AddressLine = request.AddressLine,
            City = request.City,
            CountryCode = request.CountryCode,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };

        _db.Customers.Add(customer);
        await _db.SaveChangesAsync(cancellationToken);

        return CreatedAtAction(nameof(GetById), new { id = customer.Id }, CustomerDto.FromDomain(customer));
    }

    [HttpPut("{id:guid}")]
    public async Task<IActionResult> Update(Guid id, UpdateCustomerRequest request, CancellationToken cancellationToken)
    {
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (customer is null)
        {
            return NotFound();
        }

        customer.Name = request.Name;
        customer.Email = request.Email;
        customer.AddressLine = request.AddressLine;
        customer.City = request.City;
        customer.CountryCode = request.CountryCode;
        customer.IsActive = request.IsActive;

        await _db.SaveChangesAsync(cancellationToken);
        return Ok(CustomerDto.FromDomain(customer));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        if (customer is null)
        {
            return NotFound();
        }

        _db.Customers.Remove(customer);
        await _db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }
}
