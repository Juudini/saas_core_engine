using FluentAssertions;
using SaaS.CoreEngine.Api.Domain;
using Xunit;

namespace SaaS.CoreEngine.IntegrationTests.Billing;

/// <summary>
/// Acceptance: pure unit tests for invoice total calculation - no database
/// required. Covers subtotal/tax/total arithmetic and 2-decimal rounding, since a
/// mismatch here is an accounting defect, not a cosmetic rounding difference.
/// </summary>
public sealed class InvoiceCalculatorTests
{
    [Fact]
    public void Single_Line_Computes_Subtotal_Tax_And_Total_Correctly()
    {
        var lines = new[]
        {
            new InvoiceCalculator.LineInput(Guid.NewGuid(), "Widget", Quantity: 2m, UnitPrice: 10.00m, TaxRate: 0.21m),
        };

        var totals = InvoiceCalculator.Calculate(lines);

        totals.Subtotal.Should().Be(20.00m);
        totals.TaxTotal.Should().Be(4.20m);
        totals.Total.Should().Be(24.20m);
    }

    [Fact]
    public void Multiple_Lines_Sum_Correctly()
    {
        var lines = new[]
        {
            new InvoiceCalculator.LineInput(Guid.NewGuid(), "Widget", 2m, 10.00m, 0.21m),
            new InvoiceCalculator.LineInput(Guid.NewGuid(), "Gadget", 1m, 50.00m, 0.10m),
        };

        var totals = InvoiceCalculator.Calculate(lines);

        // Widget: 20.00 + 4.20 tax; Gadget: 50.00 + 5.00 tax
        totals.Subtotal.Should().Be(70.00m);
        totals.TaxTotal.Should().Be(9.20m);
        totals.Total.Should().Be(79.20m);
    }

    [Fact]
    public void Line_Total_Rounds_To_Two_Decimal_Places()
    {
        var lines = new[]
        {
            // 3 * 3.335 = 10.005 -> rounds to 10.01 (away from zero at the midpoint)
            new InvoiceCalculator.LineInput(Guid.NewGuid(), "Odd Price Item", 3m, 3.335m, 0m),
        };

        var totals = InvoiceCalculator.Calculate(lines);

        totals.Subtotal.Should().Be(10.01m);
    }

    [Fact]
    public void Zero_Tax_Rate_Produces_Zero_Tax_Total()
    {
        var lines = new[]
        {
            new InvoiceCalculator.LineInput(Guid.NewGuid(), "Tax Exempt Item", 5m, 20.00m, 0m),
        };

        var totals = InvoiceCalculator.Calculate(lines);

        totals.TaxTotal.Should().Be(0m);
        totals.Total.Should().Be(totals.Subtotal);
    }

    [Fact]
    public void Empty_Line_List_Produces_Zero_Totals()
    {
        var totals = InvoiceCalculator.Calculate(Array.Empty<InvoiceCalculator.LineInput>());

        totals.Subtotal.Should().Be(0m);
        totals.TaxTotal.Should().Be(0m);
        totals.Total.Should().Be(0m);
        totals.Lines.Should().BeEmpty();
    }

    [Fact]
    public void Line_Result_Preserves_The_Snapshot_Values_Passed_In()
    {
        var productId = Guid.NewGuid();
        var lines = new[]
        {
            new InvoiceCalculator.LineInput(productId, "Snapshot Description", 1m, 99.99m, 0.15m),
        };

        var totals = InvoiceCalculator.Calculate(lines);

        var line = totals.Lines.Single();
        line.ProductId.Should().Be(productId);
        line.Description.Should().Be("Snapshot Description");
        line.UnitPrice.Should().Be(99.99m);
        line.TaxRate.Should().Be(0.15m);
    }
}
