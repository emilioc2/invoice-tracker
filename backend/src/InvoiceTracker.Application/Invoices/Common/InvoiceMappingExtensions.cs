using InvoiceTracker.Domain.Entities;

namespace InvoiceTracker.Application.Invoices.Common;

public static class InvoiceMappingExtensions
{
    /// <param name="includePayments">
    /// False for list rows, whose query does not load the payments.
    /// </param>
    public static InvoiceDto ToDto(this Invoice invoice, string? clientName = null, bool includePayments = true) =>
        new(
            invoice.Id,
            invoice.ClientId,
            invoice.InvoiceNumber,
            invoice.CreatedAtDate,
            invoice.IssueDate,
            invoice.DueDate,
            invoice.Status.ToString(),
            invoice.Subtotal,
            invoice.TaxRate,
            invoice.TaxAmount,
            invoice.Total,
            invoice.Notes,
            invoice.PaymentDetails,
            invoice.LastModifiedDate,
            invoice.ArchivedAt,
            invoice.LineItems.Select(li => li.ToDto()).ToList(),
            clientName,
            invoice.AmountPaid,
            invoice.BalanceDue,
            includePayments
                ? invoice.Payments.OrderBy(p => p.CreatedAt).ThenBy(p => p.Id).Select(p => p.ToDto()).ToList()
                : null);

    public static PaymentDto ToDto(this Payment payment) =>
        new(
            payment.Id,
            payment.Amount,
            payment.PaidAt,
            payment.Method,
            payment.Reference,
            payment.CreatedAt,
            payment.VoidedAt,
            payment.VoidReason);

    public static InvoiceLineItemDto ToDto(this InvoiceLineItem lineItem) =>
        new(lineItem.Id, lineItem.Description, lineItem.Quantity, lineItem.UnitPrice, lineItem.LineTotal);
}
