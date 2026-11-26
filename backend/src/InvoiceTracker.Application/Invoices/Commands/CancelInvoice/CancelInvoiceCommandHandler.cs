using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Application.Common.Persistence;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Domain.Exceptions;
using MediatR;

namespace InvoiceTracker.Application.Invoices.Commands.CancelInvoice;

public class CancelInvoiceCommandHandler : IRequestHandler<CancelInvoiceCommand, InvoiceDto>
{
    private readonly IApplicationDbContext _dbContext;
    private readonly ICurrentUserService _currentUserService;

    public CancelInvoiceCommandHandler(IApplicationDbContext dbContext, ICurrentUserService currentUserService)
    {
        _dbContext = dbContext;
        _currentUserService = currentUserService;
    }

    public async Task<InvoiceDto> Handle(CancelInvoiceCommand request, CancellationToken cancellationToken)
    {
        var businessId = _currentUserService.BusinessId!.Value;

        var invoice = await _dbContext.Invoices
            .WithDetails()
            .GetForBusinessOrThrowAsync(request.Id, businessId, "Invoice not found.", cancellationToken);

        // Per the status workflow: Draft/Unpaid/Overdue can be cancelled, and only while no money
        // is recorded against the invoice. TransitionTo encodes this centrally (see Invoice.cs).
        try
        {
            invoice.TransitionTo(InvoiceStatus.Cancelled);
        }
        catch (InvalidInvoiceStatusTransitionException)
        {
            throw new BadRequestException(invoice.AmountPaid > 0
                ? "An invoice with a recorded payment cannot be cancelled. Void its payments first."
                : "Only a Draft, Unpaid, or Overdue invoice can be cancelled.");
        }

        invoice.LastModifiedDate = DateTime.UtcNow;

        await _dbContext.SaveChangesAsync(cancellationToken);

        return invoice.ToDto();
    }
}
