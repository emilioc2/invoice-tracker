using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Application.Common.Persistence;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using MediatR;

namespace InvoiceTracker.Application.Invoices.Commands.MarkInvoicePaid;

/// <summary>Records one payment for the whole balance due, if any, and sets the invoice to Paid.</summary>
public class MarkInvoicePaidCommandHandler : IRequestHandler<MarkInvoicePaidCommand, InvoiceDto>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly ICurrentUserService _currentUserService;
    private readonly TimeProvider _timeProvider;

    public MarkInvoicePaidCommandHandler(
        IApplicationDbContext dbContext, ICurrentUserService currentUserService, TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _currentUserService = currentUserService;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<InvoiceDto> Handle(MarkInvoicePaidCommand request, CancellationToken cancellationToken)
    {
        var businessId = _currentUserService.BusinessId!.Value;

        var invoice = await _dbContext.Invoices
            .WithDetails()
            .GetForBusinessOrThrowAsync(request.Id, businessId, "Invoice not found.", cancellationToken);

        if (invoice.ArchivedAt is not null)
        {
            throw new BadRequestException("An archived invoice cannot be marked as Paid.");
        }

        if (!invoice.CanTakePayment())
        {
            throw new BadRequestException("Only an Unpaid, PartiallyPaid, or Overdue invoice can be marked as Paid.");
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        if (invoice.BalanceDue > 0)
        {
            _dbContext.Payments.Add(new Payment
            {
                Id = Guid.NewGuid(),
                BusinessId = businessId,
                InvoiceId = invoice.Id,
                Amount = invoice.BalanceDue,
                PaidAt = DateOnly.FromDateTime(now),
                IdempotencyKey = Guid.NewGuid(),
                RecordedByUserId = _currentUserService.UserId!.Value,
                CreatedAt = now
            });
            invoice.AmountPaid = invoice.Total;
        }

        invoice.TransitionTo(InvoiceStatus.Paid);
        invoice.LastModifiedDate = now;

        await _dbContext.SaveChangesAsync(cancellationToken);

        return invoice.ToDto();
    }
}
