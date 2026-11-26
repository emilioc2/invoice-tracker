using InvoiceTracker.Domain.Entities;

namespace InvoiceTracker.Application.Invoices.Common;

/// <summary>
/// Server-side-only computation of an invoice's financial fields — shared by create and update
/// (while still Draft) so the two handlers can never drift. The client supplies line items
/// (Description/Quantity/UnitPrice) and TaxRate; everything here is derived, never accepted
/// directly from a request. Every computed amount is rounded to 2 decimals away from zero at each
/// step, matching the numeric(18,2) columns, so returned values equal stored ones and a balance can
/// be paid off exactly.
/// </summary>
public static class InvoiceTotalsCalculator
{
    public static List<InvoiceLineItem> BuildLineItems(IEnumerable<InvoiceLineItemRequest> requests) =>
        requests
            .Select(r => new InvoiceLineItem
            {
                Id = Guid.NewGuid(),
                Description = r.Description,
                Quantity = r.Quantity,
                UnitPrice = r.UnitPrice,
                LineTotal = Round(r.Quantity * r.UnitPrice)
            })
            .ToList();

    public static (decimal Subtotal, decimal TaxAmount, decimal Total) Calculate(
        IEnumerable<InvoiceLineItem> lineItems, decimal taxRate)
    {
        var subtotal = lineItems.Sum(li => Round(li.LineTotal));
        var taxAmount = Round(subtotal * taxRate);
        var total = subtotal + taxAmount;
        return (subtotal, taxAmount, total);
    }

    private static decimal Round(decimal amount) => Math.Round(amount, 2, MidpointRounding.AwayFromZero);
}
