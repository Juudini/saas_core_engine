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
    private readonly TimeProvider _timeProvider;

    public CustomersController(BillingDbContext db, TimeProvider timeProvider)
    {
        _db = db;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Rejects payloads the database would reject anyway - previously an
    /// oversized name or a malformed email reached Postgres and surfaced as a
    /// 500 instead of a 400 the caller could act on.
    /// </summary>
    private static string? Validate(string? name, string? taxId, string? email, string? countryCode)
    {
        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(taxId) || string.IsNullOrWhiteSpace(email))
        {
            return "name, taxId and email are required.";
        }

        if (name.Length > 256 || taxId.Length > 64 || email.Length > 256)
        {
            return "name and email must be at most 256 characters, taxId at most 64.";
        }

        if (!email.Contains('@', StringComparison.Ordinal) || email.StartsWith('@') || email.EndsWith('@'))
        {
            return "email must be a valid email address.";
        }

        if (countryCode is not null && (countryCode.Length != 2 || !countryCode.All(char.IsAsciiLetter)))
        {
            return "countryCode must be a 2-letter ISO 3166-1 alpha-2 code.";
        }

        return null;
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] PageRequest page, CancellationToken cancellationToken)
    {
        // ThenBy(Id) keeps paging stable: ordering by Name alone leaves ties in
        // an unspecified order, so a row can appear on two pages or on none.
        var query = _db.Customers.AsNoTracking().OrderBy(c => c.Name).ThenBy(c => c.Id);
        var total = await query.CountAsync(cancellationToken);
        var customers = await query.Skip(page.Skip).Take(page.Take).ToListAsync(cancellationToken);

        return Ok(PagedResponse.Create(customers.Select(CustomerDto.FromDomain).ToList(), total, page));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
    {
        var customer = await _db.Customers.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);
        return customer is null ? NotFound() : Ok(CustomerDto.FromDomain(customer));
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateCustomerRequest request, CancellationToken cancellationToken)
    {
        if (Validate(request.Name, request.TaxId, request.Email, request.CountryCode) is { } validationError)
        {
            return this.Problem(StatusCodes.Status400BadRequest, validationError);
        }

        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Name = request.Name.Trim(),
            TaxId = request.TaxId.Trim(),
            Email = request.Email.Trim(),
            AddressLine = request.AddressLine,
            City = request.City,
            CountryCode = request.CountryCode?.ToUpperInvariant(),
            IsActive = true,
            CreatedAt = _timeProvider.GetUtcNow(),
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

        if (Validate(request.Name, customer.TaxId, request.Email, request.CountryCode) is { } validationError)
        {
            return this.Problem(StatusCodes.Status400BadRequest, validationError);
        }

        customer.Name = request.Name.Trim();
        customer.Email = request.Email.Trim();
        customer.AddressLine = request.AddressLine;
        customer.City = request.City;
        customer.CountryCode = request.CountryCode?.ToUpperInvariant();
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
