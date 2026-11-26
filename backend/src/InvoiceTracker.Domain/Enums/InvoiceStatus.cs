namespace InvoiceTracker.Domain.Enums;

public enum InvoiceStatus
{
    Draft,
    Unpaid,
    PartiallyPaid,
    Overdue,
    Paid,
    Cancelled
}
