using SaaS.CoreEngine.Api.Domain;

namespace SaaS.CoreEngine.Api.Domain;

/// <summary>
/// Pure calculation logic for invoice totals, extracted from the controller so it
/// can be unit tested without a database. Rounds to 2 decimal places at the line
/// level (matching numeric(18,2) storage) before summing, so stored totals always
/// match what independent recalculation would produce - a mismatch here is exactly
/// the kind of rounding drift billing systems cannot tolerate.
/// </summary>
public static class InvoiceCalculator
{
    public sealed record LineInput(Guid ProductId, string Description, decimal Quantity, decimal UnitPrice, decimal TaxRate);

    public sealed record LineResult(Guid ProductId, string Description, decimal Quantity, decimal UnitPrice, decimal TaxRate, decimal LineTotal, decimal LineTax);

    public sealed record InvoiceTotals(IReadOnlyList<LineResult> Lines, decimal Subtotal, decimal TaxTotal, decimal Total);

    public static InvoiceTotals Calculate(IReadOnlyList<LineInput> lines)
    {
        var results = new List<LineResult>(lines.Count);
        decimal subtotal = 0m;
        decimal taxTotal = 0m;

        foreach (var line in lines)
        {
            var lineTotal = Math.Round(line.Quantity * line.UnitPrice, 2, MidpointRounding.AwayFromZero);
            var lineTax = Math.Round(lineTotal * line.TaxRate, 2, MidpointRounding.AwayFromZero);

            results.Add(new LineResult(line.ProductId, line.Description, line.Quantity, line.UnitPrice, line.TaxRate, lineTotal, lineTax));

            subtotal += lineTotal;
            taxTotal += lineTax;
        }

        return new InvoiceTotals(results, subtotal, taxTotal, subtotal + taxTotal);
    }
}
