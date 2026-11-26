using FluentAssertions;
using InvoiceTracker.Application.Invoices.Commands.RecordPayment;
using InvoiceTracker.Application.Invoices.Commands.VoidPayment;
using InvoiceTracker.UnitTests.TestSupport;

namespace InvoiceTracker.UnitTests.Invoices;

public class PaymentCommandValidatorTests
{
    // Late in the UTC day, so "today" is unambiguous.
    private static readonly SettableTimeProvider Clock = new()
    {
        UtcNow = new DateTimeOffset(2026, 3, 10, 23, 30, 0, TimeSpan.Zero)
    };

    private static readonly DateOnly Today = new(2026, 3, 10);

    private static RecordPaymentCommand Valid() =>
        new(Guid.NewGuid(), 10.50m, Today, "EFT", "REF", Guid.NewGuid());

    private static IEnumerable<string> Errors(RecordPaymentCommand command) =>
        new RecordPaymentCommandValidator(Clock).Validate(command).Errors.Select(e => e.PropertyName);

    [Fact]
    public void ValidCommands_Pass()
    {
        Errors(Valid()).Should().BeEmpty();
        Errors(Valid() with { Method = null, Reference = null }).Should().BeEmpty();
        Errors(Valid() with { PaidAt = Today.AddDays(1) }).Should().BeEmpty("users ahead of UTC are allowed one day");
        Errors(Valid() with { PaidAt = new DateOnly(1999, 1, 1) }).Should().BeEmpty("there is no lower bound");
        Errors(Valid() with { Method = new string('m', 50), Reference = new string('r', 200) }).Should().BeEmpty();
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("1.001")]
    public void BadAmount_IsRejected(string amount) =>
        Errors(Valid() with { Amount = decimal.Parse(amount, System.Globalization.CultureInfo.InvariantCulture) })
            .Should().Contain(nameof(RecordPaymentCommand.Amount));

    [Fact]
    public void PaidAt_MissingOrMoreThanOneDayAhead_IsRejected()
    {
        Errors(Valid() with { PaidAt = null }).Should().Contain(nameof(RecordPaymentCommand.PaidAt));
        Errors(Valid() with { PaidAt = Today.AddDays(2) }).Should().Contain(nameof(RecordPaymentCommand.PaidAt));
    }

    [Fact]
    public void MissingOrEmptyKey_IsRejected()
    {
        Errors(Valid() with { IdempotencyKey = null }).Should().Contain(nameof(RecordPaymentCommand.IdempotencyKey));
        Errors(Valid() with { IdempotencyKey = Guid.Empty }).Should().Contain(nameof(RecordPaymentCommand.IdempotencyKey));
    }

    [Fact]
    public void OverlongMethodOrReference_IsRejected()
    {
        Errors(Valid() with { Method = new string('m', 51) }).Should().Contain(nameof(RecordPaymentCommand.Method));
        Errors(Valid() with { Reference = new string('r', 201) }).Should().Contain(nameof(RecordPaymentCommand.Reference));
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    [InlineData("Wrong amount", true)]
    public void VoidReason_IsRequired(string? reason, bool valid) =>
        new VoidPaymentCommandValidator()
            .Validate(new VoidPaymentCommand(Guid.NewGuid(), Guid.NewGuid(), reason))
            .IsValid.Should().Be(valid);

    [Theory]
    [InlineData(500, true)]
    [InlineData(501, false)]
    public void VoidReason_IsAtMost500Characters(int length, bool valid) =>
        new VoidPaymentCommandValidator()
            .Validate(new VoidPaymentCommand(Guid.NewGuid(), Guid.NewGuid(), new string('x', length)))
            .IsValid.Should().Be(valid);
}
