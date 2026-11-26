using FluentValidation;
using InvoiceTracker.Application.Common.Validation;
using InvoiceTracker.Application.Invoices.Common;

namespace InvoiceTracker.Application.Invoices.Commands.CreateInvoice;

public class CreateInvoiceCommandValidator : AbstractValidator<CreateInvoiceCommand>
{
    public CreateInvoiceCommandValidator()
    {
        RuleFor(x => x.ClientId)
            .NotEmpty();

        RuleFor(x => x.DueDate)
            .NotEmpty();

        RuleFor(x => x.TaxRate)
            .TaxRateRules();

        RuleFor(x => x.Notes)
            .MaximumLength(2000);

        RuleFor(x => x.PaymentDetails)
            .MaximumLength(2000);

        RuleFor(x => x.LineItems)
            .NotEmpty()
            .WithMessage("At least one line item is required.");

        RuleForEach(x => x.LineItems).SetValidator(new InvoiceLineItemRequestValidator());

        this.InvoiceTotalRules(x => x.LineItems, x => x.TaxRate);
    }
}

public class InvoiceLineItemRequestValidator : AbstractValidator<InvoiceLineItemRequest>
{
    public InvoiceLineItemRequestValidator()
    {
        RuleFor(x => x.Description)
            .NotEmpty()
            .MaximumLength(500);

        RuleFor(x => x.Quantity)
            .GreaterThan(0m)
            .LessThanOrEqualTo(RuleBuilderExtensions.MaxQuantity)
            .MaxDecimalPlaces(2);

        RuleFor(x => x.UnitPrice)
            .GreaterThanOrEqualTo(0m)
            .LessThanOrEqualTo(RuleBuilderExtensions.MaxUnitPrice)
            .MaxDecimalPlaces(2);
    }
}
