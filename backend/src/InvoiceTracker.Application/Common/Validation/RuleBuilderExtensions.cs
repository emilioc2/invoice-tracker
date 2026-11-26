using System.Linq.Expressions;
using FluentValidation;
using InvoiceTracker.Application.Invoices.Common;

namespace InvoiceTracker.Application.Common.Validation;

/// <summary>
/// Shared FluentValidation rule sets used by more than one validator. Per
/// architecture.md's "Shared rules across validators" note, a rule used by multiple
/// validators belongs here once instead of being copy-pasted into each validator, so the
/// policy can't silently diverge between entry points.
/// </summary>
public static class RuleBuilderExtensions
{
    // Inclusive maximums, per architecture.md's "Maximum values".
    public const decimal MaxQuantity = 1_000_000m;
    public const decimal MaxUnitPrice = 1_000_000_000m;
    public const decimal MaxInvoiceTotal = 999_999_999_999.99m;

    /// <summary>
    /// Password-strength rules shared by <c>RegisterCommandValidator</c> and
    /// <c>ResetPasswordCommandValidator</c>: at least 8 characters, with at least one
    /// uppercase letter, one lowercase letter, and one digit. Does not include
    /// <c>NotEmpty()</c> — callers add that themselves alongside this rule set.
    /// </summary>
    public static IRuleBuilderOptions<T, string> PasswordRules<T>(this IRuleBuilder<T, string> ruleBuilder)
    {
        return ruleBuilder
            .MinimumLength(8)
            .Matches("[A-Z]").WithMessage("Password must contain at least one uppercase letter.")
            .Matches("[a-z]").WithMessage("Password must contain at least one lowercase letter.")
            .Matches("[0-9]").WithMessage("Password must contain at least one digit.");
    }

    /// <summary>
    /// Phone format rules shared by <c>CreateClientCommandValidator</c> and
    /// <c>UpdateClientCommandValidator</c>: at most 15 characters, digits only (no <c>+</c>,
    /// spaces, dashes, parentheses, or letters). Phone is optional on <c>Client</c>, so a
    /// <c>null</c>/empty value passes -- callers add <c>NotEmpty()</c> themselves if they ever
    /// need to require it.
    /// </summary>
    public static IRuleBuilderOptions<T, string?> PhoneRules<T>(this IRuleBuilder<T, string?> ruleBuilder)
    {
        return ruleBuilder
            .MaximumLength(15)
            .Matches("^[0-9]*$").WithMessage("Phone must contain digits only.");
    }

    /// <summary>
    /// Rejects values with more decimal places than the column stores, which would otherwise be
    /// rounded on save and change the totals on the next recalculation. Counted on the numeric
    /// value, so trailing zeros do not count.
    /// </summary>
    public static IRuleBuilderOptions<T, decimal> MaxDecimalPlaces<T>(
        this IRuleBuilder<T, decimal> ruleBuilder, int places)
    {
        return ruleBuilder
            .Must(value => value == Math.Round(value, places))
            .WithMessage($"{{PropertyName}} must have at most {places} decimal places.");
    }

    /// <summary>
    /// Tax rate rules shared by <c>CreateInvoiceCommandValidator</c> and
    /// <c>UpdateInvoiceCommandValidator</c>: a fraction (not a percentage) from 0 to 1, e.g. 0.08
    /// for 8%, with at most 6 decimal places (4 as a percentage).
    /// </summary>
    public static IRuleBuilderOptions<T, decimal> TaxRateRules<T>(this IRuleBuilder<T, decimal> ruleBuilder)
    {
        return ruleBuilder
            .InclusiveBetween(0m, 1m)
            .MaxDecimalPlaces(6);
    }

    /// <summary>
    /// Invoice total maximum shared by <c>CreateInvoiceCommandValidator</c> and
    /// <c>UpdateInvoiceCommandValidator</c>, computed with <see cref="InvoiceTotalsCalculator"/> so
    /// it equals the value that would be stored. Runs only when every line item and the tax rate are
    /// within their own ranges: multiplying unbounded values could throw
    /// <see cref="OverflowException"/>.
    /// </summary>
    public static void InvoiceTotalRules<T>(
        this AbstractValidator<T> validator,
        Expression<Func<T, List<InvoiceLineItemRequest>>> lineItemsSelector,
        Func<T, decimal> taxRateSelector)
    {
        var lineItemsOf = lineItemsSelector.Compile();

        validator.RuleFor(lineItemsSelector)
            .Must((request, lineItems) => InvoiceTotalsCalculator.Calculate(
                InvoiceTotalsCalculator.BuildLineItems(lineItems), taxRateSelector(request)).Total <= MaxInvoiceTotal)
            .WithMessage("The invoice total including tax must not exceed 999,999,999,999.99.")
            .When(request =>
                taxRateSelector(request) is >= 0m and <= 1m
                && lineItemsOf(request) is { } lineItems
                && lineItems.All(li => li is
                {
                    Quantity: > 0m and <= MaxQuantity,
                    UnitPrice: >= 0m and <= MaxUnitPrice
                }));
    }

    /// <summary>
    /// Pagination bounds shared by every list query validator: <c>PageNumber</c> must be at
    /// least 1, and <c>PageSize</c> must be between 1 and 100 (inclusive).
    /// </summary>
    public static void PaginationRules<T>(
        this AbstractValidator<T> validator,
        Expression<Func<T, int>> pageNumberSelector,
        Expression<Func<T, int>> pageSizeSelector)
    {
        validator.RuleFor(pageNumberSelector).GreaterThanOrEqualTo(1);
        validator.RuleFor(pageSizeSelector).InclusiveBetween(1, 100);
    }
}
