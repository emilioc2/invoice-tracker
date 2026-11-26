using InvoiceTracker.Application.Invoices.Common;
using MediatR;

namespace InvoiceTracker.Application.Invoices.Commands.VoidPayment;

/// <summary>Corrects a wrongly recorded payment. The row is kept and marked as voided.</summary>
public record VoidPaymentCommand(Guid InvoiceId, Guid PaymentId, string? Reason) : IRequest<InvoiceDto>;
