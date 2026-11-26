using System.Globalization;
using FluentAssertions;
using FluentValidation.Results;
using InvoiceTracker.Application.Invoices.Commands.CreateInvoice;
using InvoiceTracker.Application.Invoices.Commands.UpdateInvoice;
using InvoiceTracker.Application.Invoices.Common;

namespace InvoiceTracker.UnitTests.Invoices;

/// <summary>
/// architecture.md's "Maximum values": every case runs against both the create and the update
/// validator.
/// </summary>
public class InvoiceMaximumValueValidatorTests
{
    private const string Create = "create";
    private const string Update = "update";

    private static decimal Dec(string value) => decimal.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);

    private static InvoiceLineItemRequest Line(string quantity, string unitPrice) =>
        new("Work", Dec(quantity), Dec(unitPrice));

    private static ValidationResult Validate(string command, decimal taxRate, params InvoiceLineItemRequest[] lines)
    {
        var dueDate = DateTime.UtcNow.AddDays(30);
        return command == Create
            ? new CreateInvoiceCommandValidator().Validate(
                new CreateInvoiceCommand(Guid.NewGuid(), dueDate, taxRate, null, lines.ToList()))
            : new UpdateInvoiceCommandValidator().Validate(
                new UpdateInvoiceCommand(Guid.NewGuid(), Guid.NewGuid(), dueDate, taxRate, null, lines.ToList()));
    }

    private static IEnumerable<string> Keys(ValidationResult result) =>
        result.Errors.Select(e => e.PropertyName);

    [Theory]
    [InlineData(Create, "1000000", "1")]
    [InlineData(Update, "1000000", "1")]
    [InlineData(Create, "1", "1000000000")]
    [InlineData(Update, "1", "1000000000")]
    public void QuantityAndUnitPriceAtTheirMaximum_AreAccepted(string command, string quantity, string unitPrice)
    {
        Validate(command, 0m, Line(quantity, unitPrice)).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(Create, "1000000.01", "1", "LineItems[0].Quantity")]
    [InlineData(Update, "1000000.01", "1", "LineItems[0].Quantity")]
    [InlineData(Create, "1", "1000000000.01", "LineItems[0].UnitPrice")]
    [InlineData(Update, "1", "1000000000.01", "LineItems[0].UnitPrice")]
    public void QuantityOrUnitPriceAboveItsMaximum_IsRejected_NamingOnlyThatField(
        string command, string quantity, string unitPrice, string key)
    {
        Keys(Validate(command, 0m, Line(quantity, unitPrice))).Should().Equal(key);
    }

    [Theory]
    [InlineData(Create)]
    [InlineData(Update)]
    public void TotalExactlyAtTheMaximum_IsAccepted(string command)
    {
        // 999,999,999,990.00 + 9.99
        Validate(command, 0m, Line("1000", "999999999.99"), Line("1", "9.99")).IsValid.Should().BeTrue();
    }

    [Theory]
    [InlineData(Create)]
    [InlineData(Update)]
    public void NextTotalAboveTheMaximum_IsRejected_NamingTheLineItems(string command)
    {
        // 1,000,000,000,000.00
        Keys(Validate(command, 0m, Line("1000", "1000000000"))).Should().Equal("LineItems");
    }

    [Theory]
    [InlineData(Create)]
    [InlineData(Update)]
    public void TotalAboveTheMaximumOnlyOnceTaxIsAdded_IsRejected(string command)
    {
        var line = Line("1000", "999999999");

        Validate(command, 0m, line).IsValid.Should().BeTrue();
        Keys(Validate(command, 0.000001m, line)).Should().Equal("LineItems");
    }

    [Theory]
    [InlineData(Create)]
    [InlineData(Update)]
    public void TotalAboveTheMaximumOnlyAsTheSumOfLineItems_IsRejected(string command)
    {
        var half = Line("500", "1000000000");

        Validate(command, 0m, half).IsValid.Should().BeTrue();
        Keys(Validate(command, 0m, half, half)).Should().Equal("LineItems");
    }

    [Theory]
    [InlineData(Create, "1e17", "1e17", "0")]
    [InlineData(Update, "1e17", "1e17", "0")]
    [InlineData(Create, "1e20", "1e20", "0.1")]
    [InlineData(Update, "1e20", "1e20", "0.1")]
    [InlineData(Create, "79228162514264337593543950335", "79228162514264337593543950335", "1")]
    [InlineData(Update, "79228162514264337593543950335", "79228162514264337593543950335", "1")]
    public void VeryLargeQuantityAndUnitPrice_ProduceFieldErrors_NotAnException(
        string command, string quantity, string unitPrice, string taxRate)
    {
        var result = Validate(command, Dec(taxRate), Line(quantity, "1"), Line("1", unitPrice), Line(quantity, unitPrice));

        Keys(result).Should().Contain(new[]
        {
            "LineItems[0].Quantity", "LineItems[1].UnitPrice", "LineItems[2].Quantity", "LineItems[2].UnitPrice"
        });
        Keys(result).Should().NotContain("LineItems");
    }

    [Theory]
    [InlineData(Create)]
    [InlineData(Update)]
    public void VeryLargeNegativeValues_ProduceFieldErrors_NotAnException(string command)
    {
        var result = Validate(command, 1m, new InvoiceLineItemRequest("Work", decimal.MinValue, decimal.MinValue));

        Keys(result).Distinct().Should().BeEquivalentTo("LineItems[0].Quantity", "LineItems[0].UnitPrice");
    }

    [Theory]
    [InlineData(Create)]
    [InlineData(Update)]
    public void VeryLargeTaxRate_ProducesATaxRateError_NotAnException(string command)
    {
        var result = Validate(command, decimal.MaxValue, Line("1000000", "1000000000"));

        Keys(result).Distinct().Should().Equal("TaxRate");
    }
}
