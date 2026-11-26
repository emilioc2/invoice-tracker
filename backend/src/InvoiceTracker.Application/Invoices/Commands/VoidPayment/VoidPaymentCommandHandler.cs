using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Application.Common.Persistence;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using MediatR;

namespace InvoiceTracker.Application.Invoices.Commands.VoidPayment;

/// <summary>
/// Owner only (enforced on the endpoint). Writes no OutboxMessage: an invoice that becomes Overdue
/// this way gets no automatic reminder.
/// </summary>
public class VoidPaymentCommandHandler : IRequestHandler<VoidPaymentCommand, InvoiceDto>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly ICurrentUserService _currentUserService;
    private readonly TimeProvider _timeProvider;

    public VoidPaymentCommandHandler(
        IApplicationDbContext dbContext, ICurrentUserService currentUserService, TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _currentUserService = currentUserService;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<InvoiceDto> Handle(VoidPaymentCommand request, CancellationToken cancellationToken)
    {
        var businessId = _currentUserService.BusinessId!.Value;

        var invoice = await _dbContext.Invoices
            .WithDetails()
            .GetForBusinessOrThrowAsync(request.InvoiceId, businessId, "Invoice not found.", cancellationToken);

        // Looked up within this invoice, so another invoice's (or business's) payment is not found.
        var payment = invoice.Payments.FirstOrDefault(p => p.Id == request.PaymentId)
            ?? throw new NotFoundException("Payment not found.");

        if (invoice.ArchivedAt is not null)
        {
            throw new BadRequestException("A payment on an archived invoice cannot be voided.");
        }

        if (payment.VoidedAt is not null)
        {
            throw new BadRequestException("This payment has already been voided.");
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        payment.VoidedAt = now;
        payment.VoidedByUserId = _currentUserService.UserId!.Value;
        payment.VoidReason = request.Reason;
        invoice.AmountPaid -= payment.Amount;
        invoice.LastModifiedDate = now;

        var target = StatusAfterVoid(invoice, now);
        if (target != invoice.Status)
        {
            invoice.TransitionTo(target);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        return invoice.ToDto();
    }

    private static InvoiceStatus StatusAfterVoid(Invoice invoice, DateTime now)
    {
        // An Overdue invoice stays Overdue: its due date is fixed once sent, and the workflow has
        // no way back from Overdue other than being paid or cancelled.
        if (invoice.Status == InvoiceStatus.Overdue || invoice.DueDate < Invoice.OverdueCutoff(now))
        {
            return InvoiceStatus.Overdue;
        }

        return invoice.AmountPaid > 0 ? InvoiceStatus.PartiallyPaid : InvoiceStatus.Unpaid;
    }
}
