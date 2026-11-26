using FluentValidation.TestHelper;
using InvoiceTracker.Application.Invoices.Commands.UpdateInvoice;
using InvoiceTracker.Application.Invoices.Common;

namespace InvoiceTracker.UnitTests.Invoices;

/// <summary>
/// <see cref="FluentValidation.TestHelper"/>-based tests for every rule actually declared by
/// <see cref="UpdateInvoiceCommandValidator"/> — the same shape of rules as
/// <see cref="CreateInvoiceCommandValidatorTests"/> plus the extra required <c>Id</c>.
/// </summary>
public class UpdateInvoiceCommandValidatorTests
{
    private readonly UpdateInvoiceCommandValidator _validator = new();

    private static UpdateInvoiceCommand MakeValidCommand() => new(
        Guid.NewGuid(),
        Guid.NewGuid(),
        DateTime.UtcNow.AddDays(30),
        0.08m,
        "Thanks for your business",
        new List<InvoiceLineItemRequest> { new("Consulting", 2m, 150m) });

    [Fact]
    public void ValidCommand_PassesWithNoErrors()
    {
        var result = _validator.TestValidate(MakeValidCommand());
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Fact]
    public void EmptyId_IsRejected()
    {
        var command = MakeValidCommand() with { Id = Guid.Empty };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor(x => x.Id);
    }

    [Fact]
    public void EmptyClientId_IsRejected()
    {
        var command = MakeValidCommand() with { ClientId = Guid.Empty };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor(x => x.ClientId);
    }

    [Fact]
    public void DefaultDueDate_IsRejected()
    {
        var command = MakeValidCommand() with { DueDate = default };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor(x => x.DueDate);
    }

    [Theory]
    [InlineData(-0.01)]
    [InlineData(1.01)]
    public void TaxRateOutsideZeroToOneInclusive_IsRejected(decimal taxRate)
    {
        var command = MakeValidCommand() with { TaxRate = taxRate };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor(x => x.TaxRate);
    }

    [Fact]
    public void NotesLongerThan2000Characters_IsRejected()
    {
        var command = MakeValidCommand() with { Notes = new string('a', 2001) };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor(x => x.Notes);
    }

    [Fact]
    public void EmptyLineItems_IsRejected()
    {
        var command = MakeValidCommand() with { LineItems = new List<InvoiceLineItemRequest>() };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor(x => x.LineItems);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void LineItemWithZeroOrNegativeQuantity_IsRejected(decimal quantity)
    {
        var command = MakeValidCommand() with
        {
            LineItems = new List<InvoiceLineItemRequest> { new("Widget", quantity, 10m) }
        };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor("LineItems[0].Quantity");
    }

    [Fact]
    public void LineItemWithNegativeUnitPrice_IsRejected()
    {
        var command = MakeValidCommand() with
        {
            LineItems = new List<InvoiceLineItemRequest> { new("Widget", 1m, -0.01m) }
        };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor("LineItems[0].UnitPrice");
    }

    [Fact]
    public void LineItemWithEmptyDescription_IsRejected()
    {
        var command = MakeValidCommand() with
        {
            LineItems = new List<InvoiceLineItemRequest> { new("", 1m, 10m) }
        };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor("LineItems[0].Description");
    }

    // Strings, so each case keeps the exact decimal (and its trailing zeros).
    private static decimal Dec(string value) => decimal.Parse(value, System.Globalization.CultureInfo.InvariantCulture);

    [Theory]
    [InlineData("2")]
    [InlineData("0.01")]
    [InlineData("1.25")]
    [InlineData("1.500")]
    [InlineData("1234567.8900000")]
    public void QuantityAndUnitPriceWithAtMostTwoDecimals_AreAccepted(string value)
    {
        var command = MakeValidCommand() with
        {
            LineItems = new List<InvoiceLineItemRequest> { new("Widget", Dec(value), Dec(value)) }
        };
        var result = _validator.TestValidate(command);
        result.ShouldNotHaveAnyValidationErrors();
    }

    [Theory]
    [InlineData("0.001")]
    [InlineData("0.335")]
    [InlineData("1.005")]
    [InlineData("10.0000001")]
    public void QuantityAndUnitPriceWithMoreThanTwoDecimals_AreRejected_NamingEachField(string value)
    {
        var command = MakeValidCommand() with
        {
            LineItems = new List<InvoiceLineItemRequest>
            {
                new("Fine", 1m, 1m),
                new("Widget", Dec(value), Dec(value))
            }
        };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor("LineItems[1].Quantity");
        result.ShouldHaveValidationErrorFor("LineItems[1].UnitPrice");
        result.ShouldNotHaveValidationErrorFor("LineItems[0].Quantity");
        result.ShouldNotHaveValidationErrorFor("LineItems[0].UnitPrice");
    }

    [Theory]
    [InlineData("0.07125")]
    [InlineData("0.14975")]
    [InlineData("0.123456")]
    [InlineData("0.000001")]
    [InlineData("0.07125000")]
    [InlineData("1.0000000")]
    public void TaxRateWithAtMostSixDecimals_IsAccepted(string taxRate)
    {
        var command = MakeValidCommand() with { TaxRate = Dec(taxRate) };
        var result = _validator.TestValidate(command);
        result.ShouldNotHaveValidationErrorFor(x => x.TaxRate);
    }

    [Theory]
    [InlineData("0.1234567")]
    [InlineData("0.0000001")]
    [InlineData("0.07125000000000001")]
    public void TaxRateWithMoreThanSixDecimals_IsRejected(string taxRate)
    {
        var command = MakeValidCommand() with { TaxRate = Dec(taxRate) };
        var result = _validator.TestValidate(command);
        result.ShouldHaveValidationErrorFor(x => x.TaxRate);
    }
}
