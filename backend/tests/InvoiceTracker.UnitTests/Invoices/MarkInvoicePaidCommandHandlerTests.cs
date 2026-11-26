using FluentAssertions;
using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Invoices.Commands.MarkInvoicePaid;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.UnitTests.TestSupport;

namespace InvoiceTracker.UnitTests.Invoices;

/// <summary>
/// Status-transition unit tests for <see cref="MarkInvoicePaidCommandHandler"/>
/// (Unpaid/Overdue -> Paid) per architecture.md's test plan: both valid starting statuses
/// succeed, every other starting status is rejected — including the explicit "throws for an
/// invoice not in Unpaid/Overdue" case architecture.md calls out by name.
/// </summary>
public class MarkInvoicePaidCommandHandlerTests
{
    [Theory]
    [InlineData(InvoiceStatus.PartiallyPaid)]
    [InlineData(InvoiceStatus.Overdue)]
    public async Task AfterAPartPayment_RecordsOnePaymentForTheBalance(InvoiceStatus status)
    {
        using var s = await PaymentScenario.CreateAsync(status, paid: 400m);

        var result = await new MarkInvoicePaidCommandHandler(s.Db, s.User, s.Clock)
            .Handle(new MarkInvoicePaidCommand(s.Invoice.Id), CancellationToken.None);

        result.Status.Should().Be(nameof(InvoiceStatus.Paid));
        result.AmountPaid.Should().Be(1000m);
        result.BalanceDue.Should().Be(0m);
        result.Payments.Should().HaveCount(2);
        var added = s.Db.Payments.Single(p => p.Amount == 600m);
        added.PaidAt.Should().Be(PaymentScenario.Today);
        added.Method.Should().BeNull();
        added.Reference.Should().BeNull();
        added.IdempotencyKey.Should().NotBeEmpty();
        added.RecordedByUserId.Should().Be(s.User.UserId);
        added.BusinessId.Should().Be(s.Business.Id);
    }

    [Fact]
    public async Task ZeroBalance_RecordsNoPayment()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.Unpaid);
        s.Invoice.Total = 0m;
        await s.Db.SaveChangesAsync();

        var result = await new MarkInvoicePaidCommandHandler(s.Db, s.User, s.Clock)
            .Handle(new MarkInvoicePaidCommand(s.Invoice.Id), CancellationToken.None);

        result.Status.Should().Be(nameof(InvoiceStatus.Paid));
        result.Payments.Should().BeEmpty();
        s.Db.Payments.Should().BeEmpty();
    }

    [Fact]
    public async Task ArchivedInvoice_IsRejected()
    {
        using var s = await PaymentScenario.CreateAsync(InvoiceStatus.Unpaid, archived: true);

        var act = () => new MarkInvoicePaidCommandHandler(s.Db, s.User, s.Clock)
            .Handle(new MarkInvoicePaidCommand(s.Invoice.Id), CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>();
        s.Invoice.Status.Should().Be(InvoiceStatus.Unpaid);
        s.Db.Payments.Should().BeEmpty();
    }

    [Theory]
    [InlineData(InvoiceStatus.Unpaid)]
    [InlineData(InvoiceStatus.PartiallyPaid)]
    [InlineData(InvoiceStatus.Overdue)]
    public async Task UnpaidOrOverdueInvoice_IsMarkedPaidSuccessfully(InvoiceStatus startingStatus)
    {
        using var db = TestApplicationDbContext.Create();
        var business = InvoiceSeeding.MakeBusiness();
        var client = InvoiceSeeding.MakeClient(business.Id);
        var invoice = InvoiceSeeding.MakeInvoice(business.Id, client.Id, startingStatus);

        db.Businesses.Add(business);
        db.Clients.Add(client);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        var handler = new MarkInvoicePaidCommandHandler(db, new TestCurrentUserService(business.Id));
        var result = await handler.Handle(new MarkInvoicePaidCommand(invoice.Id), CancellationToken.None);

        result.Status.Should().Be(nameof(InvoiceStatus.Paid));

        var reloaded = db.Invoices.Single(i => i.Id == invoice.Id);
        reloaded.Status.Should().Be(InvoiceStatus.Paid);
    }

    [Theory]
    [InlineData(InvoiceStatus.Draft)]
    [InlineData(InvoiceStatus.Paid)]
    [InlineData(InvoiceStatus.Cancelled)]
    public async Task InvoiceNotUnpaidOrOverdue_ThrowsBadRequest_AndStatusIsUnchanged(InvoiceStatus startingStatus)
    {
        using var db = TestApplicationDbContext.Create();
        var business = InvoiceSeeding.MakeBusiness();
        var client = InvoiceSeeding.MakeClient(business.Id);
        var invoice = InvoiceSeeding.MakeInvoice(business.Id, client.Id, startingStatus);

        db.Businesses.Add(business);
        db.Clients.Add(client);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        var handler = new MarkInvoicePaidCommandHandler(db, new TestCurrentUserService(business.Id));

        var act = () => handler.Handle(new MarkInvoicePaidCommand(invoice.Id), CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>();

        var reloaded = db.Invoices.Single(i => i.Id == invoice.Id);
        reloaded.Status.Should().Be(startingStatus);
    }

    [Fact]
    public async Task InvoiceFromAnotherBusiness_IsTreatedAsNotFound()
    {
        using var db = TestApplicationDbContext.Create();
        var business = InvoiceSeeding.MakeBusiness();
        var otherBusiness = InvoiceSeeding.MakeBusiness("Other Co", "other@example.com");
        var client = InvoiceSeeding.MakeClient(business.Id);
        var invoice = InvoiceSeeding.MakeInvoice(business.Id, client.Id, InvoiceStatus.Unpaid);

        db.Businesses.AddRange(business, otherBusiness);
        db.Clients.Add(client);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        var handler = new MarkInvoicePaidCommandHandler(db, new TestCurrentUserService(otherBusiness.Id));

        var act = () => handler.Handle(new MarkInvoicePaidCommand(invoice.Id), CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>();
    }
}
