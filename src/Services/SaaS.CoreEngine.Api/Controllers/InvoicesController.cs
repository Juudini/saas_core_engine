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
    private readonly TimeProvider _timeProvider;

    public InvoicesController(BillingDbContext db, IFeatureFlagService featureFlags, TimeProvider timeProvider)
    {
        _db = db;
        _featureFlags = featureFlags;
        _timeProvider = timeProvider;
    }

    [HttpGet]
    public async Task<IActionResult> List([FromQuery] PageRequest page, CancellationToken cancellationToken)
    {
        // Paged and projected: the previous unbounded List() eagerly loaded every
        // line item of every invoice a tenant had ever issued into memory.
        var query = _db.Invoices.AsNoTracking().OrderByDescending(i => i.IssueDate).ThenBy(i => i.Id);
        var total = await query.CountAsync(cancellationToken);
        var invoices = await query
            .Skip(page.Skip)
            .Take(page.Take)
            .Include(i => i.LineItems)
            .ToListAsync(cancellationToken);

        return Ok(PagedResponse.Create(invoices.Select(InvoiceDto.FromDomain).ToList(), total, page));
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetById(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await _db.Invoices
            .AsNoTracking()
            .Include(i => i.LineItems)
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken);

        return invoice is null ? NotFound() : Ok(InvoiceDto.FromDomain(invoice));
    }

    [HttpPost]
    public async Task<IActionResult> Create(CreateInvoiceRequest request, CancellationToken cancellationToken)
    {
        if (request.LineItems is null || request.LineItems.Count == 0)
        {
            return this.Problem(StatusCodes.Status400BadRequest, "At least one line item is required.");
        }

        if (request.LineItems.Any(l => l.Quantity <= 0))
        {
            return this.Problem(StatusCodes.Status400BadRequest, "Every line item quantity must be greater than zero.");
        }

        if (!CurrencyCode.IsValid(request.Currency))
        {
            return this.Problem(StatusCodes.Status400BadRequest, "currency must be a 3-letter ISO 4217 code.");
        }

        if (request.DueDate < request.IssueDate)
        {
            return this.Problem(StatusCodes.Status400BadRequest, "dueDate cannot be earlier than issueDate.");
        }

        var customer = await _db.Customers.FirstOrDefaultAsync(c => c.Id == request.CustomerId, cancellationToken);
        if (customer is null)
        {
            return this.Problem(StatusCodes.Status400BadRequest, $"Customer '{request.CustomerId}' not found.");
        }

        // Quota is counted over the CURRENT calendar month on the server clock,
        // not the client-supplied IssueDate: attributing usage to a date the
        // caller chooses let anyone backdate their way past the plan limit.
        // CreatedAt is timestamptz, so both bounds are DateTimeOffset - Npgsql
        // refuses to compare it against a DateTime of Unspecified kind.
        var utcNow = _timeProvider.GetUtcNow();
        var monthStart = new DateTimeOffset(utcNow.Year, utcNow.Month, 1, 0, 0, 0, TimeSpan.Zero);
        var monthEnd = monthStart.AddMonths(1);

        var productIds = request.LineItems.Select(l => l.ProductId).Distinct().ToList();
        var products = await _db.Products.Where(p => productIds.Contains(p.Id)).ToListAsync(cancellationToken);
        var productsById = products.ToDictionary(p => p.Id);

        // Guid? rather than Guid.Empty as the sentinel: a request naming the
        // all-zero product id previously slipped past this check and 500'd on
        // the dictionary lookup below.
        Guid? missingProductId = productIds.Cast<Guid?>().FirstOrDefault(id => !productsById.ContainsKey(id!.Value));
        if (missingProductId is not null)
        {
            return this.Problem(StatusCodes.Status400BadRequest, $"Product '{missingProductId}' not found.");
        }

        var inactiveProduct = products.FirstOrDefault(p => !p.IsActive);
        if (inactiveProduct is not null)
        {
            return this.Problem(StatusCodes.Status400BadRequest, $"Product '{inactiveProduct.Sku}' is not active.");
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

        // A quota that cannot bind needs no serialization. EnsureWithinQuota
        // returns immediately when the plan defines no such quota or sets -1
        // (unlimited), so taking a SERIALIZABLE transaction for those tenants
        // buys nothing and costs a great deal: the month COUNT takes an SIRead
        // predicate lock over the same range every concurrent INSERT writes
        // into, which is the textbook write-skew shape - so SSI aborts all but
        // one of any overlapping set. Enterprise tenants, the ones explicitly
        // marked unlimited and by definition the highest-volume, would have paid
        // the most contention for a check that can never fail.
        var quotaLimit = _featureFlags.GetQuota(InvoicesPerMonthQuotaKey);
        if (quotaLimit is null or -1)
        {
            return await CreateInvoiceAsync(request, customer, totals, cancellationToken);
        }

        // Serializable makes the quota check-then-insert atomic, but that is
        // precisely the isolation level that aborts honest work: two concurrent
        // creates counting the same month legitimately produce SQLSTATE 40001,
        // which Postgres documents as "retry the whole transaction". Retrying
        // here keeps that an implementation detail instead of a 500 the caller
        // has to understand. A fresh transaction per attempt is required - an
        // aborted one cannot be reused.
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                return await CreateWithinQuotaAsync(request, customer, totals, monthStart, monthEnd, cancellationToken);
            }
            catch (Exception ex) when (IsConcurrencyRetryable(ex))
            {
                if (attempt > MaxSerializationRetries)
                {
                    // Out of attempts. Answering 503 + Retry-After rather than
                    // letting the raw 40001 escape: no handler claims class-40
                    // SQLSTATEs (they are deliberately NOT availability
                    // failures), so it would surface as exactly the opaque 500
                    // this retry loop exists to prevent - one that pages on-call
                    // and trips client circuit breakers for a purely transient
                    // condition the caller could safely retry.
                    Response.Headers.RetryAfter = "1";
                    return this.Problem(StatusCodes.Status503ServiceUnavailable,
                        "Too many concurrent invoice creations for this tenant. Retry shortly.");
                }

                _db.ChangeTracker.Clear();
                // Jittered backoff longer than one transaction round-trip, so
                // colliding retries genuinely spread out instead of re-colliding.
                await Task.Delay(Random.Shared.Next(25, 120) * attempt, cancellationToken);
            }
        }
    }

    private const int MaxSerializationRetries = 4;

    /// <summary>
    /// SQLSTATE 40001 (serialization_failure) and 40P01 (deadlock_detected) are
    /// the two outcomes Postgres expects the application to retry rather than
    /// report. Everything else falls through to the exception handlers.
    /// </summary>
    private static bool IsConcurrencyRetryable(Exception exception)
    {
        for (var current = exception; current is not null; current = current.InnerException)
        {
            if (current is Npgsql.PostgresException { SqlState: "40001" or "40P01" })
            {
                return true;
            }
        }

        return false;
    }

    private async Task<IActionResult> CreateWithinQuotaAsync(
        CreateInvoiceRequest request,
        Customer customer,
        InvoiceCalculator.InvoiceTotals totals,
        DateTimeOffset monthStart,
        DateTimeOffset monthEnd,
        CancellationToken cancellationToken)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(
            System.Data.IsolationLevel.Serializable, cancellationToken);

        var issuedThisMonth = await _db.Invoices
            .CountAsync(i => i.CreatedAt >= monthStart && i.CreatedAt < monthEnd, cancellationToken);

        _featureFlags.EnsureWithinQuota(InvoicesPerMonthQuotaKey, issuedThisMonth);

        var result = await CreateInvoiceAsync(request, customer, totals, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return result;
    }

    /// <summary>
    /// Builds and persists the invoice. Runs inside the caller's transaction
    /// when a quota has to be enforced atomically, and standalone when the
    /// tenant's plan has no binding quota.
    /// </summary>
    private async Task<IActionResult> CreateInvoiceAsync(
        CreateInvoiceRequest request,
        Customer customer,
        InvoiceCalculator.InvoiceTotals totals,
        CancellationToken cancellationToken)
    {
        var now = _timeProvider.GetUtcNow();
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            Number = await GenerateInvoiceNumberAsync(cancellationToken),
            CustomerId = customer.Id,
            IssueDate = request.IssueDate,
            DueDate = request.DueDate,
            Status = InvoiceStatus.Draft,
            Currency = request.Currency.ToUpperInvariant(),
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

    /// <summary>
    /// Moves an invoice through its lifecycle (Draft -> Issued -> Paid, or Void
    /// from either non-terminal state). Without this the InvoiceStatus enum was
    /// modeled but unreachable: every invoice stayed Draft forever.
    /// </summary>
    [HttpPost("{id:guid}/status")]
    public async Task<IActionResult> ChangeStatus(Guid id, ChangeInvoiceStatusRequest request, CancellationToken cancellationToken)
    {
        if (!Enum.TryParse<InvoiceStatus>(request.Status, ignoreCase: true, out var target))
        {
            return this.Problem(StatusCodes.Status400BadRequest,
                $"Unknown status '{request.Status}'. Valid values: {string.Join(", ", Enum.GetNames<InvoiceStatus>())}.");
        }

        var invoice = await _db.Invoices.Include(i => i.LineItems).FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        // Idempotent: a client whose request timed out after the transition
        // committed must be able to retry without getting a 409 for work that
        // already succeeded.
        if (invoice.Status == target)
        {
            return Ok(InvoiceDto.FromDomain(invoice));
        }

        if (!InvoiceLifecycle.CanTransition(invoice.Status, target))
        {
            return this.Problem(StatusCodes.Status409Conflict,
                $"An invoice cannot move from {invoice.Status} to {target}.");
        }

        invoice.Status = target;
        invoice.UpdatedAt = _timeProvider.GetUtcNow();
        await _db.SaveChangesAsync(cancellationToken);

        return Ok(InvoiceDto.FromDomain(invoice));
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, CancellationToken cancellationToken)
    {
        var invoice = await _db.Invoices.FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        // Only drafts are erasable. Deleting an issued or paid invoice destroys
        // a financial record and silently rewrites the tenant's audit history.
        if (invoice.Status != InvoiceStatus.Draft)
        {
            // Only suggest voiding when voiding is actually a legal move from
            // here - telling the caller to Void an already-Void or Paid invoice
            // just sends them into a second 409.
            var remedy = InvoiceLifecycle.CanTransition(invoice.Status, InvoiceStatus.Void)
                ? " Void it instead."
                : $" An invoice in {invoice.Status} is final and cannot be removed.";

            return this.Problem(StatusCodes.Status409Conflict,
                $"Only Draft invoices can be deleted; invoice '{invoice.Number}' is {invoice.Status}.{remedy}");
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
        var invoice = await _db.Invoices.AsNoTracking().Include(i => i.LineItems)
            .FirstOrDefaultAsync(i => i.Id == id, cancellationToken);
        if (invoice is null)
        {
            return NotFound();
        }

        return Ok(new { message = $"PDF export for invoice '{invoice.Number}' would be generated here.", invoiceId = invoice.Id });
    }

    private async Task<string> GenerateInvoiceNumberAsync(CancellationToken cancellationToken)
    {
        // A database sequence, not COUNT(*)+1. Counting was wrong twice over:
        // two concurrent creates read the same count and produced the same
        // number (unique-index violation -> 500), and after any delete the
        // count went backwards so the NEXT create deterministically collided
        // with an existing number - a tenant could permanently break invoice
        // creation just by deleting one invoice.
        //
        // Sequential per-tenant numbering stays trivial because each tenant's
        // database is isolated, so the sequence needs no cross-tenant
        // coordination - a concrete benefit of Database per Tenant, see SDD
        // section 5.2. Numbers may have gaps (rolled-back transactions); live
        // duplicates are the thing that must never happen.
        // The column MUST be aliased "Value": SqlQuery<T> wraps the statement in
        // a subquery and projects a column of that exact name, so a bare
        // SELECT nextval(...) (column "nextval") fails at execution time.
        var next = await _db.Database
            .SqlQuery<long>($"SELECT nextval('invoice_number_seq') AS \"Value\"")
            .SingleAsync(cancellationToken);

        return $"INV-{next:D6}";
    }
}
