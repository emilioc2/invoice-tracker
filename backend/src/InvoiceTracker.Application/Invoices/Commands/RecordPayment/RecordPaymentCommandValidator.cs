using FluentValidation;

namespace InvoiceTracker.Application.Invoices.Commands.RecordPayment;

public class RecordPaymentCommandValidator : AbstractValidator<RecordPaymentCommand>
{
    public RecordPaymentCommandValidator(TimeProvider? timeProvider = null)
    {
        var clock = timeProvider ?? TimeProvider.System;

        RuleFor(x => x.Amount)
            .GreaterThan(0)
            .Must(amount => amount == Math.Round(amount, 2))
            .WithMessage("Amount can have at most 2 decimal places.");

        // One day of allowance covers users ahead of UTC. There is no lower bound.
        RuleFor(x => x.PaidAt)
            .NotNull()
            .Must(paidAt => paidAt is null || paidAt <= DateOnly.FromDateTime(clock.GetUtcNow().UtcDateTime).AddDays(1))
            .WithMessage("Payment date cannot be in the future.");

        // NotEmpty alone lets Guid.Empty through for a nullable Guid.
        RuleFor(x => x.IdempotencyKey).NotEmpty().NotEqual(Guid.Empty);
        RuleFor(x => x.Method).MaximumLength(50);
        RuleFor(x => x.Reference).MaximumLength(200);
    }
}
