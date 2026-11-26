using FluentAssertions;
using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Invoices.Commands.CancelInvoice;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.UnitTests.TestSupport;

namespace InvoiceTracker.UnitTests.Invoices;

/// <summary>
/// Status-transition unit tests for <see cref="CancelInvoiceCommandHandler"/>
/// (Draft/Unpaid/Overdue -> Cancelled) per architecture.md's test plan: every valid starting status
/// succeeds; every other starting status is rejected — explicitly including Paid -> Cancelled,
/// which requirements.md calls out by name as never allowed.
/// </summary>
public class CancelInvoiceCommandHandlerTests
{
    [Theory]
    [InlineData(InvoiceStatus.Draft)]
    [InlineData(InvoiceStatus.Unpaid)]
    [InlineData(InvoiceStatus.Overdue)]
    public async Task DraftUnpaidOrOverdueInvoice_IsCancelledSuccessfully(InvoiceStatus startingStatus)
    {
        using var db = TestApplicationDbContext.Create();
        var business = InvoiceSeeding.MakeBusiness();
        var client = InvoiceSeeding.MakeClient(business.Id);
        var invoice = InvoiceSeeding.MakeInvoice(business.Id, client.Id, startingStatus);

        db.Businesses.Add(business);
        db.Clients.Add(client);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        var handler = new CancelInvoiceCommandHandler(db, new TestCurrentUserService(business.Id));
        var result = await handler.Handle(new CancelInvoiceCommand(invoice.Id), CancellationToken.None);

        result.Status.Should().Be(nameof(InvoiceStatus.Cancelled));

        var reloaded = db.Invoices.Single(i => i.Id == invoice.Id);
        reloaded.Status.Should().Be(InvoiceStatus.Cancelled);
    }

    [Fact]
    public async Task PaidInvoice_CannotBeCancelled_ThrowsBadRequest()
    {
        using var db = TestApplicationDbContext.Create();
        var business = InvoiceSeeding.MakeBusiness();
        var client = InvoiceSeeding.MakeClient(business.Id);
        var invoice = InvoiceSeeding.MakeInvoice(business.Id, client.Id, InvoiceStatus.Paid);

        db.Businesses.Add(business);
        db.Clients.Add(client);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        var handler = new CancelInvoiceCommandHandler(db, new TestCurrentUserService(business.Id));

        var act = () => handler.Handle(new CancelInvoiceCommand(invoice.Id), CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>();

        var reloaded = db.Invoices.Single(i => i.Id == invoice.Id);
        reloaded.Status.Should().Be(InvoiceStatus.Paid);
    }

    [Fact]
    public async Task AlreadyCancelledInvoice_CannotBeCancelledAgain_ThrowsBadRequest()
    {
        using var db = TestApplicationDbContext.Create();
        var business = InvoiceSeeding.MakeBusiness();
        var client = InvoiceSeeding.MakeClient(business.Id);
        var invoice = InvoiceSeeding.MakeInvoice(business.Id, client.Id, InvoiceStatus.Cancelled);

        db.Businesses.Add(business);
        db.Clients.Add(client);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        var handler = new CancelInvoiceCommandHandler(db, new TestCurrentUserService(business.Id));

        var act = () => handler.Handle(new CancelInvoiceCommand(invoice.Id), CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>();

        var reloaded = db.Invoices.Single(i => i.Id == invoice.Id);
        reloaded.Status.Should().Be(InvoiceStatus.Cancelled);
    }

    [Fact]
    public async Task InvoiceFromAnotherBusiness_IsTreatedAsNotFound()
    {
        using var db = TestApplicationDbContext.Create();
        var business = InvoiceSeeding.MakeBusiness();
        var otherBusiness = InvoiceSeeding.MakeBusiness("Other Co", "other@example.com");
        var client = InvoiceSeeding.MakeClient(business.Id);
        var invoice = InvoiceSeeding.MakeInvoice(business.Id, client.Id, InvoiceStatus.Draft);

        db.Businesses.AddRange(business, otherBusiness);
        db.Clients.Add(client);
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();

        var handler = new CancelInvoiceCommandHandler(db, new TestCurrentUserService(otherBusiness.Id));

        var act = () => handler.Handle(new CancelInvoiceCommand(invoice.Id), CancellationToken.None);

        await act.Should().ThrowAsync<NotFoundException>();
    }

    [Theory]
    [InlineData(InvoiceStatus.PartiallyPaid)]
    [InlineData(InvoiceStatus.Overdue)]
    public async Task WithANonVoidedPayment_IsRejected(InvoiceStatus status)
    {
        using var s = await PaymentScenario.CreateAsync(status, paid: 100m);

        var act = () => new CancelInvoiceCommandHandler(s.Db, s.User)
            .Handle(new CancelInvoiceCommand(s.Invoice.Id), CancellationToken.None);

        await act.Should().ThrowAsync<BadRequestException>().WithMessage("*payment*");
        s.Invoice.Status.Should().Be(status);
    }

    [Theory]
    [InlineData(InvoiceStatus.Unpaid)]
    [InlineData(InvoiceStatus.Overdue)]
    public async Task OnceEveryPaymentIsVoided_IsAllowed_AndReturnsTheLedger(InvoiceStatus status)
    {
        using var s = await PaymentScenario.CreateAsync(status);
        var voided = PaymentScenario.MakePayment(s.Invoice, 100m);
        voided.VoidedAt = PaymentScenario.Now;
        s.Db.Payments.Add(voided);
        await s.Db.SaveChangesAsync();

        var result = await new CancelInvoiceCommandHandler(s.Db, s.User)
            .Handle(new CancelInvoiceCommand(s.Invoice.Id), CancellationToken.None);

        result.Status.Should().Be(nameof(InvoiceStatus.Cancelled));
        result.Payments.Should().ContainSingle();
    }
}
