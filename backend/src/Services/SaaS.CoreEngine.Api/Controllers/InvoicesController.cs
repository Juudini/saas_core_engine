using BuildingBlocks.MultiTenancy;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using SaaS.CoreEngine.Api.Contracts;
using SaaS.CoreEngine.Api.Domain;
using SaaS.CoreEngine.Api.Infrastructure;

namespace SaaS.CoreEngine.Api.Controllers;

[ApiController]
[Route("api/invoices")]
[Authorize]
public sealed class InvoicesController : ControllerBase
{
    private const string InvoicesPerMonthQuotaKey = "invoices.per_month";
    private const string ExportPdfFeatureKey = "invoices.export.pdf";

    private readonly BillingDbContext _db;
    private readonly IFeatureFlagService _featureFlags;

    public InvoicesController(BillingDbContext db, IFeatureFlagService featureFlags)
    {
        _db = db;
        _featureFlags = featureFlags;
    }

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken cancellationToken)
    {
        var invoices = await _db.Invoices
            .Include(i => i.LineItems)
            .OrderByDescending(i => i.IssueDate)
            .ToListAsync(cancellationToken);

        return Ok(invoices.Select(InvoiceDto.FromDomain));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await _db.Invoices
            .Include(i => i.LineItems)
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken);

        return invoice is null ? NotFound() : Ok(InvoiceDto.FromDomain(invoice));
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateInvoiceRequest request, CancellationToken cancellationToken)
    {
        if (request.LineItems is null || request.LineItems.Count == 0)
        {
            return BadRequest(new { error = "At least one line item is required." });
        }

        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == request.CustomerId, cancellationToken);
        if (customer is null)
        {
            return BadRequest(new { error = $"Customer '{request.CustomerId}' not found." });
        }

        // Enforce the plan's invoices.per_month quota before creating anything -
        // counts invoices issued within the current calendar month only, distinct
        // from the all-time sequential Number generated below.
        var monthStart = new DateOnly(request.IssueDate.Year, request.IssueDate.Month, 1);
        var monthEnd = monthStart.AddMonths(1);
        var issuedThisMonth = await _db.Invoices
            .CountAsync(i => i.IssueDate >= monthStart && i.IssueDate < monthEnd, cancellationToken);

        try
        {
            _featureFlags.EnsureWithinQuota(InvoicesPerMonthQuotaKey, issuedThisMonth);
        }
        catch (QuotaExceededException ex)
        {
            return StatusCode(StatusCodes.Status403Forbidden, new
            {
                error = "Monthly invoice quota exceeded.",
                quotaKey = ex.QuotaKey,
                limit = ex.Limit,
                currentUsage = ex.CurrentUsage,
            });
        }

        var productIds = request.LineItems.Select(l => l.ProductId).Distinct().ToList();
        var products = await _db.Products.Where(p => productIds.Contains(p.Id)).ToListAsync(cancellationToken);
        var productsById = products.ToDictionary(p => p.Id);

        var missingProductId = productIds.FirstOrDefault(id => !productsById.ContainsKey(id));
        if (missingProductId != Guid.Empty)
        {
            return BadRequest(new { error = $"Product '{missingProductId}' not found." });
        }

        // Snapshot description/unitPrice/taxRate from the product NOW - later
        // changes to the product must never rewrite this invoice's history, see
        // SDD section 5.2 and the InvoiceLineItem domain comment.
        var lineInputs = request.LineItems.Select(l =>
        {
            var product = productsById[l.ProductId];
            return new InvoiceCalculator.LineInput(product.Id, product.Name, l.Quantity, product.UnitPrice, product.TaxRate);
        }).ToList();

        var totals = InvoiceCalculator.Calculate(lineInputs);

        var now = DateTimeOffset.UtcNow;
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            Number = await GenerateInvoiceNumberAsync(cancellationToken),
            CustomerId = customer.Id,
            IssueDate = request.IssueDate,
            DueDate = request.DueDate,
            Status = InvoiceStatus.Draft,
            Currency = request.Currency,
            Subtotal = totals.Subtotal,
            TaxTotal = totals.TaxTotal,
            Total = totals.Total,
            Notes = request.Notes,
            CreatedAt = now,
            UpdatedAt = now,
        };

        var sortOrder = 0;
        foreach (var line in totals.Lines)
        {
            invoice.LineItems.Add(new InvoiceLineItem
            {
                Id = Guid.NewGuid(),
                InvoiceId = invoice.Id,
                ProductId = line.ProductId,
                Description = line.Description,
                Quantity = line.Quantity,
                UnitPrice = line.UnitPrice,
                TaxRate = line.TaxRate,
                LineTotal = line.LineTotal,
                SortOrder = sortOrder++,
            });
        }

        _db.Invoices.Add(invoice);
        await _db.SaveChangesAsync(cancellationToken);

        return CreatedAtAction(nameof(GetById), new { id = invoice.Id }, InvoiceDto.FromDomain(invoice));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await _db.Invoices.FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        _db.Invoices.Remove(invoice);
        await _db.SaveChangesAsync(cancellationToken);
        return NoContent();
    }

    /// <summary>
    /// acceptance: same URL, two tenants, two outcomes - a Starter tenant
    /// gets 403 with a required_plan hint, a Pro tenant gets 200. No PDF is
    /// actually generated here (out of scope); this endpoint exists to
    /// demonstrate the feature gate end-to-end.
    /// </summary>
    [HttpGet("{id:guid}/export-pdf")]
    [RequiresFeature(ExportPdfFeatureKey, RequiredPlan = "pro")]
    public async Task<IActionResult> ExportPdf(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await _db.Invoices.Include(i => i.LineItems).FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        return Ok(new { message = $"PDF export for invoice '{invoice.Number}' would be generated here.", invoiceId = invoice.Id });
    }

    private async Task<string> GenerateInvoiceNumberAsync(CancellationToken cancellationToken)
    {
        // Sequential per-tenant numbering: since each tenant's database is
        // isolated, no cross-tenant coordination is needed and there is no
        // contention between tenants - a concrete benefit of Database per Tenant,
        // see SDD section 5.2.
        var count = await _db.Invoices.CountAsync(cancellationToken);
        return $"INV-{count + 1:D6}";
    }
}
