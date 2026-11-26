using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Application.Common.Persistence;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using MediatR;

namespace InvoiceTracker.Application.Invoices.Commands.RecordPayment;

/// <summary>
/// The payment, AmountPaid and any status change are saved together. The invoice row is always
/// written, so its concurrency token protects the balance: of two concurrent writers the loser
/// applies nothing and gets a 409.
/// </summary>
public class RecordPaymentCommandHandler : IRequestHandler<RecordPaymentCommand, InvoiceDto>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly ICurrentUserService _currentUserService;
    private readonly TimeProvider _timeProvider;

    public RecordPaymentCommandHandler(
        IApplicationDbContext dbContext, ICurrentUserService currentUserService, TimeProvider? timeProvider = null)
    {
        _dbContext = dbContext;
        _currentUserService = currentUserService;
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    public async Task<InvoiceDto> Handle(RecordPaymentCommand request, CancellationToken cancellationToken)
    {
        var businessId = _currentUserService.BusinessId!.Value;

        var invoice = await _dbContext.Invoices
            .WithDetails()
            .GetForBusinessOrThrowAsync(request.InvoiceId, businessId, "Invoice not found.", cancellationToken);

        // Before every other check, so a retry of the payment that settled the invoice succeeds.
        var existing = invoice.Payments.FirstOrDefault(p => p.IdempotencyKey == request.IdempotencyKey!.Value);
        if (existing is not null)
        {
            if (existing.Amount != request.Amount || existing.PaidAt != request.PaidAt!.Value)
            {
                throw new ConflictException("This idempotency key was already used for a different payment.");
            }

            return invoice.ToDto();
        }

        if (invoice.ArchivedAt is not null)
        {
            throw new BadRequestException("A payment cannot be recorded for an archived invoice.");
        }

        if (!invoice.CanTakePayment())
        {
            throw new BadRequestException(
                "A payment can only be recorded for an Unpaid, PartiallyPaid, or Overdue invoice.");
        }

        if (request.Amount > invoice.BalanceDue)
        {
            throw new BadRequestException("The payment is larger than the balance due.");
        }

        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // Added through the DbSet, not the navigation: a pre-set key reached only by fixup would be
        // tracked as an existing row.
        _dbContext.Payments.Add(new Payment
        {
            Id = Guid.NewGuid(),
            BusinessId = businessId,
            InvoiceId = invoice.Id,
            Amount = request.Amount,
            PaidAt = request.PaidAt!.Value,
            Method = string.IsNullOrWhiteSpace(request.Method) ? null : request.Method,
            Reference = string.IsNullOrWhiteSpace(request.Reference) ? null : request.Reference,
            IdempotencyKey = request.IdempotencyKey!.Value,
            RecordedByUserId = _currentUserService.UserId!.Value,
            CreatedAt = now
        });

        invoice.AmountPaid += request.Amount;
        invoice.LastModifiedDate = now;

        if (invoice.BalanceDue == 0)
        {
            invoice.TransitionTo(InvoiceStatus.Paid);
        }
        else if (invoice.Status == InvoiceStatus.Unpaid)
        {
            // A part payment leaves PartiallyPaid and Overdue as they are.
            invoice.TransitionTo(InvoiceStatus.PartiallyPaid);
        }

        await _dbContext.SaveChangesAsync(cancellationToken);

        return invoice.ToDto();
    }
}
