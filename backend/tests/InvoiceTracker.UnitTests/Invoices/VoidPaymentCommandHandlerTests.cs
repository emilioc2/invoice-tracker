using FluentAssertions;
using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Invoices.Commands.VoidPayment;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace InvoiceTracker.UnitTests.Invoices;

public class VoidPaymentCommandHandlerTests
{
    private static Task<InvoiceDto> VoidAsync(
        PaymentScenario s, Guid? paymentId = null, TestCurrentUserService? user = null) =>
        new VoidPaymentCommandHandler(s.Db, user ?? s.User, s.Clock).Handle(
            new VoidPaymentCommand(s.Invoice.Id, paymentId ?? s.Invoice.Payments.First().Id, "Entered twice"),
            CancellationToken.None);

    [Fact]
    public async Task SetsTheVoidFields_ReducesAmountPaid_AndQueuesNoEvent()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.PartiallyPaid, paid: new[] { 300m, 200m });
        var target = s.Invoice.Payments.Single(p => p.Amount == 300m);

        var result = await VoidAsync(s, target.Id);

        target.VoidedAt.Should().Be(PaymentScenario.Now);
        target.VoidedByUserId.Should().Be(s.User.UserId);
        target.VoidReason.Should().Be("Entered twice");
        result.AmountPaid.Should().Be(200m);
        result.BalanceDue.Should().Be(800m);
        result.Payments.Should().HaveCount(2).And.ContainSingle(p => p.VoidReason == "Entered twice");
        (await s.Db.Payments.CountAsync()).Should().Be(2);
        (await s.Db.OutboxMessages.CountAsync()).Should().Be(0);
    }

    // dueInDays: negative is past due, zero is due today (not past due).
    [Theory]
    [InlineData(InvoiceStatus.Paid, -1, false, InvoiceStatus.Overdue)]
    [InlineData(InvoiceStatus.Paid, -1, true, InvoiceStatus.Overdue)]
    [InlineData(InvoiceStatus.Paid, 0, true, InvoiceStatus.PartiallyPaid)]
    [InlineData(InvoiceStatus.Paid, 0, false, InvoiceStatus.Unpaid)]
    [InlineData(InvoiceStatus.PartiallyPaid, 5, true, InvoiceStatus.PartiallyPaid)]
    [InlineData(InvoiceStatus.PartiallyPaid, 5, false, InvoiceStatus.Unpaid)]
    [InlineData(InvoiceStatus.PartiallyPaid, -1, false, InvoiceStatus.Overdue)]
    [InlineData(InvoiceStatus.Overdue, -1, true, InvoiceStatus.Overdue)]
    [InlineData(InvoiceStatus.Overdue, -1, false, InvoiceStatus.Overdue)]
    public async Task ResultingStatus(InvoiceStatus from, int dueInDays, bool anotherPaymentRemains, InvoiceStatus expected)
    {
        var amounts = anotherPaymentRemains ? new[] { 600m, 400m } : new[] { 600m };
        using var s = await PaymentScenario.CreateAsync(
            from, PaymentScenario.Now.Date.AddDays(dueInDays), paid: amounts);

        var result = await VoidAsync(s, s.Invoice.Payments.Single(p => p.Amount == 600m).Id);

        result.Status.Should().Be(expected.ToString());
        (await s.Db.OutboxMessages.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AlreadyVoidedPayment_IsRejected()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.PartiallyPaid, paid: new[] { 300m, 200m });
        var id = s.Invoice.Payments.Single(p => p.Amount == 300m).Id;
        await VoidAsync(s, id);

        var act = () => VoidAsync(s, id);

        await act.Should().ThrowAsync<BadRequestException>();
        s.Invoice.AmountPaid.Should().Be(200m);
    }

    [Fact]
    public async Task ArchivedInvoice_IsRejected()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.PartiallyPaid, archived: true, paid: 300m);

        var act = () => VoidAsync(s);

        await act.Should().ThrowAsync<BadRequestException>();
        s.Invoice.AmountPaid.Should().Be(300m);
    }

    [Fact]
    public async Task UnknownPayment_OrAnotherInvoicesPayment_IsNotFound()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.PartiallyPaid, paid: 300m);
        var other = InvoiceSeeding.MakeInvoice(s.Business.Id, s.Client.Id, InvoiceStatus.PartiallyPaid, "INV-0002");
        var otherPayment = PaymentScenario.MakePayment(other, 50m);
        other.Payments.Add(otherPayment);
        s.Db.Invoices.Add(other);
        await s.Db.SaveChangesAsync();

        await ((Func<Task>)(() => VoidAsync(s, Guid.NewGuid()))).Should().ThrowAsync<NotFoundException>();
        await ((Func<Task>)(() => VoidAsync(s, otherPayment.Id))).Should().ThrowAsync<NotFoundException>();
        otherPayment.VoidedAt.Should().BeNull();
    }

    [Fact]
    public async Task AnotherBusinesssInvoice_IsNotFound()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.PartiallyPaid, paid: 300m);

        var act = () => VoidAsync(s, user: new TestCurrentUserService(Guid.NewGuid()));

        await act.Should().ThrowAsync<NotFoundException>();
    }
}
