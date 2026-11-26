using InvoiceTracker.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace InvoiceTracker.Application.Invoices.Common;

public static class InvoiceQueryExtensions
{
    /// <summary>
    /// Everything a single-invoice response carries. Kept as one query (not split) so the stored
    /// AmountPaid and the payment rows are read together.
    /// </summary>
    public static IQueryable<Invoice> WithDetails(this IQueryable<Invoice> invoices) =>
        invoices.Include(i => i.LineItems).Include(i => i.Payments);
}
