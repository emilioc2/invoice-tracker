using InvoiceTracker.Application.Invoices.Common;
using MediatR;

namespace InvoiceTracker.Application.Invoices.Commands.RecordPayment;

/// <summary>
/// Records money received against an invoice. PaidAt and IdempotencyKey are nullable only so that
/// the validator can reject a request that omits them.
/// </summary>
public record RecordPaymentCommand(
    Guid InvoiceId,
    decimal Amount,
    DateOnly? PaidAt,
    string? Method,
    string? Reference,
    Guid? IdempotencyKey) : IRequest<InvoiceDto>;
