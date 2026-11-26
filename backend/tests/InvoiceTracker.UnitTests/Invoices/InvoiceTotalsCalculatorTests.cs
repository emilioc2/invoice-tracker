using FluentAssertions;
using InvoiceTracker.Application.Invoices.Common;

namespace InvoiceTracker.UnitTests.Invoices;

/// <summary>
/// Unit tests for <see cref="InvoiceTotalsCalculator"/> per architecture.md's test plan:
/// LineTotal = Quantity x UnitPrice, Subtotal = sum of line totals, TaxAmount = Subtotal x
/// TaxRate, Total = Subtotal + TaxAmount, including a rounding/precision case.
/// </summary>
public class InvoiceTotalsCalculatorTests
{
    [Fact]
    public void BuildLineItems_ComputesLineTotal_AsQuantityTimesUnitPrice()
    {
        var requests = new List<InvoiceLineItemRequest>
        {
            new("Consulting hours", 3m, 150m),
            new("Widgets", 10m, 2.5m)
        };

        var lineItems = InvoiceTotalsCalculator.BuildLineItems(requests);

        lineItems.Should().HaveCount(2);
        lineItems[0].LineTotal.Should().Be(450m);
        lineItems[1].LineTotal.Should().Be(25m);
    }

    [Fact]
    public void Calculate_SumsLineTotalsIntoSubtotal_AndAppliesTaxRateToGetTaxAmountAndTotal()
    {
        var requests = new List<InvoiceLineItemRequest>
        {
            new("Consulting hours", 3m, 150m), // 450.00
            new("Widgets", 10m, 2.5m)          // 25.00
        };
        var lineItems = InvoiceTotalsCalculator.BuildLineItems(requests);

        var (subtotal, taxAmount, total) = InvoiceTotalsCalculator.Calculate(lineItems, 0.08m);

        subtotal.Should().Be(475m);
        taxAmount.Should().Be(38m);
        total.Should().Be(513m);
    }

    [Fact]
    public void Calculate_WithZeroTaxRate_LeavesTaxAmountZero_AndTotalEqualsSubtotal()
    {
        var lineItems = InvoiceTotalsCalculator.BuildLineItems(new List<InvoiceLineItemRequest>
        {
            new("Flat fee", 1m, 1000m)
        });

        var (subtotal, taxAmount, total) = InvoiceTotalsCalculator.Calculate(lineItems, 0m);

        subtotal.Should().Be(1000m);
        taxAmount.Should().Be(0m);
        total.Should().Be(1000m);
    }

    [Fact]
    public void Calculate_WithValuesThatDoNotDivideEvenlyToTwoDecimalPlaces_RoundsToTwoDecimals()
    {
        // 3 x 10.005 = 30.015, exactly representable in decimal, so the midpoint rounds up.
        var lineItems = InvoiceTotalsCalculator.BuildLineItems(new List<InvoiceLineItemRequest>
        {
            new("Odd unit price", 3m, 10.005m)
        });

        lineItems[0].LineTotal.Should().Be(30.02m);

        var (subtotal, taxAmount, total) = InvoiceTotalsCalculator.Calculate(lineItems, 0.1m);

        subtotal.Should().Be(30.02m);
        taxAmount.Should().Be(3.00m);
        total.Should().Be(33.02m);
    }

    [Fact]
    public void Totals_AreRoundedAwayFromZero_AtEachStep()
    {
        // Each line is 0.125, a midpoint that banker's rounding would take down to 0.12.
        var lineItems = InvoiceTotalsCalculator.BuildLineItems(new List<InvoiceLineItemRequest>
        {
            new("A", 0.5m, 0.25m),
            new("B", 0.5m, 0.25m)
        });

        var (subtotal, taxAmount, total) = InvoiceTotalsCalculator.Calculate(lineItems, 0.25m);

        lineItems.Select(l => l.LineTotal).Should().Equal(0.13m, 0.13m);
        subtotal.Should().Be(0.26m, "the rounded line totals are summed");
        taxAmount.Should().Be(0.07m, "0.065 rounds away from zero");
        total.Should().Be(0.33m);
    }
}
