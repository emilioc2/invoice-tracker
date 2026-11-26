using FluentAssertions;
using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Invoices.Commands.RecordPayment;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore;

namespace InvoiceTracker.UnitTests.Invoices;

public class RecordPaymentCommandHandlerTests
{
    private static Task<InvoiceDto> RecordAsync(
        PaymentScenario s, decimal amount, Guid? key = null, DateOnly? paidAt = null, TestCurrentUserService? user = null,
        string? method = null, string? reference = null) =>
        new RecordPaymentCommandHandler(s.Db, user ?? s.User, s.Clock).Handle(
            new RecordPaymentCommand(
                s.Invoice.Id, amount, paidAt ?? PaymentScenario.Today, method, reference, key ?? Guid.NewGuid()),
            CancellationToken.None);

    [Theory]
    [InlineData(InvoiceStatus.Unpaid, InvoiceStatus.PartiallyPaid)]
    [InlineData(InvoiceStatus.PartiallyPaid, InvoiceStatus.PartiallyPaid)]
    [InlineData(InvoiceStatus.Overdue, InvoiceStatus.Overdue)]
    public async Task PartPayment_SetsTheExpectedStatus_AndIncreasesAmountPaid(InvoiceStatus from, InvoiceStatus expected)
    {
        using var s = await PaymentScenario.CreateAsync(from);

        var result = await RecordAsync(s, 400m, method: "EFT", reference: "REF-1");

        result.Status.Should().Be(expected.ToString());
        result.AmountPaid.Should().Be(400m);
        result.BalanceDue.Should().Be(600m);
        var item = result.Payments.Should().ContainSingle().Subject;
        item.Amount.Should().Be(400m);
        item.PaidAt.Should().Be(PaymentScenario.Today);
        item.Method.Should().Be("EFT");
        item.Reference.Should().Be("REF-1");
        item.CreatedAt.Should().Be(PaymentScenario.Now);
        item.VoidedAt.Should().BeNull();

        var stored = await s.Db.Payments.SingleAsync();
        stored.BusinessId.Should().Be(s.Business.Id);
        stored.InvoiceId.Should().Be(s.Invoice.Id);
        stored.RecordedByUserId.Should().Be(s.User.UserId);
        s.Invoice.LastModifiedDate.Should().Be(PaymentScenario.Now);
    }

    [Theory]
    [InlineData(InvoiceStatus.Unpaid)]
    [InlineData(InvoiceStatus.PartiallyPaid)]
    [InlineData(InvoiceStatus.Overdue)]
    public async Task PayingTheExactBalance_GivesPaid(InvoiceStatus from)
    {
        using var s = await PaymentScenario.CreateAsync(from, paid: 250m);

        var result = await RecordAsync(s, 750m);

        result.Status.Should().Be(nameof(InvoiceStatus.Paid));
        result.BalanceDue.Should().Be(0m);
        result.AmountPaid.Should().Be(1000m);
        result.Payments.Should().HaveCount(2);
    }

    [Theory]
    [InlineData(InvoiceStatus.Draft)]
    [InlineData(InvoiceStatus.Paid)]
    [InlineData(InvoiceStatus.Cancelled)]
    public async Task StatusThatCannotTakeAPayment_IsRejected(InvoiceStatus status)
    {
        using var s = await PaymentScenario.CreateAsync(status);

        var act = () => RecordAsync(s, 1m);

        await act.Should().ThrowAsync<BadRequestException>();
        (await s.Db.Payments.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AmountAboveTheBalance_IsRejected()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.PartiallyPaid, paid: 900m);

        var act = () => RecordAsync(s, 100.01m);

        await act.Should().ThrowAsync<BadRequestException>();
        s.Invoice.AmountPaid.Should().Be(900m);
        (await s.Db.Payments.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task ArchivedInvoice_IsRejected()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.Unpaid, archived: true);

        var act = () => RecordAsync(s, 1m);

        await act.Should().ThrowAsync<BadRequestException>();
        (await s.Db.Payments.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task AnotherBusinesssInvoice_IsNotFound()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.Unpaid);

        var act = () => RecordAsync(s, 1m, user: new TestCurrentUserService(Guid.NewGuid()));

        await act.Should().ThrowAsync<NotFoundException>();
    }

    // The invoice is settled, archived, or the payment voided by the time of the retry.
    [Theory]
    [InlineData("paid")]
    [InlineData("archived")]
    [InlineData("voided")]
    public async Task RepeatedKeyWithSameAmountAndDate_RecordsNothing_AndReturnsTheInvoice(string afterwards)
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.Unpaid);
        var key = Guid.NewGuid();
        await RecordAsync(s, 1000m, key);
        if (afterwards == "archived")
        {
            s.Invoice.ArchivedAt = PaymentScenario.Now;
        }
        else if (afterwards == "voided")
        {
            (await s.Db.Payments.SingleAsync()).VoidedAt = PaymentScenario.Now;
        }

        await s.Db.SaveChangesAsync();

        // Method and reference are not compared.
        var result = await RecordAsync(s, 1000.00m, key, method: "Cash", reference: "other");

        result.Status.Should().Be(nameof(InvoiceStatus.Paid));
        result.Payments.Should().ContainSingle().Which.Method.Should().BeNull();
        (await s.Db.Payments.CountAsync()).Should().Be(1);
    }

    [Theory]
    [InlineData(99, 0)]
    [InlineData(100, -1)]
    public async Task RepeatedKeyWithDifferentAmountOrDate_IsAConflict(int amount, int dayOffset)
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.Unpaid);
        var key = Guid.NewGuid();
        await RecordAsync(s, 100m, key);

        var act = () => RecordAsync(s, amount, key, PaymentScenario.Today.AddDays(dayOffset));

        await act.Should().ThrowAsync<ConflictException>();
        s.Invoice.AmountPaid.Should().Be(100m);
        (await s.Db.Payments.CountAsync()).Should().Be(1);
    }

    [Fact]
    public async Task TheSameKeyOnAnotherInvoice_RecordsAPayment()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.Unpaid);
        var other = InvoiceSeeding.MakeInvoice(s.Business.Id, s.Client.Id, InvoiceStatus.Unpaid, "INV-0002");
        s.Db.Invoices.Add(other);
        await s.Db.SaveChangesAsync();
        var key = Guid.NewGuid();
        await RecordAsync(s, 100m, key);

        await new RecordPaymentCommandHandler(s.Db, s.User, s.Clock).Handle(
            new RecordPaymentCommand(other.Id, 100m, PaymentScenario.Today, null, null, key), CancellationToken.None);

        (await s.Db.Payments.CountAsync()).Should().Be(2);
        other.AmountPaid.Should().Be(100m);
    }
}
