using SaaS.CoreEngine.Api.Domain;

namespace SaaS.CoreEngine.Api.Contracts;

public sealed record InvoiceLineItemDto(Guid Id, Guid ProductId, string Description, decimal Quantity, decimal UnitPrice, decimal TaxRate, decimal LineTotal, int SortOrder)
{
    public static InvoiceLineItemDto FromDomain(InvoiceLineItem line) => new(
        line.Id, line.ProductId, line.Description, line.Quantity, line.UnitPrice, line.TaxRate, line.LineTotal, line.SortOrder
    );
}

public sealed record InvoiceDto(
    Guid Id, string Number, Guid CustomerId, DateOnly IssueDate, DateOnly DueDate,
    string Status, string Currency, decimal Subtotal, decimal TaxTotal, decimal Total,
    string? Notes, IReadOnlyList<InvoiceLineItemDto> LineItems)
{
    public static InvoiceDto FromDomain(Invoice invoice) => new(
        invoice.Id, invoice.Number, invoice.CustomerId, invoice.IssueDate, invoice.DueDate,
        invoice.Status.ToString(), invoice.Currency, invoice.Subtotal, invoice.TaxTotal, invoice.Total,
        invoice.Notes, invoice.LineItems.OrderBy(l => l.SortOrder).Select(InvoiceLineItemDto.FromDomain).ToList()
    );
}

public sealed record CreateInvoiceLineItemRequest(Guid ProductId, decimal Quantity);

public sealed record ChangeInvoiceStatusRequest(string Status);

public sealed record CreateInvoiceRequest(
    Guid CustomerId, DateOnly IssueDate, DateOnly DueDate, string Currency,
    string? Notes, IReadOnlyList<CreateInvoiceLineItemRequest> LineItems
);
