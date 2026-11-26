using InvoiceTracker.Domain.Common;

namespace InvoiceTracker.Domain.Entities;

/// <summary>
/// One entry in an invoice's payment ledger: money the business records as received. Never deleted;
/// a mistake is corrected by voiding it, which keeps the row.
/// </summary>
public class Payment : ITenantScopedEntity
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid InvoiceId { get; set; }
    public decimal Amount { get; set; }

    // A calendar date, not an instant.
    public DateOnly PaidAt { get; set; }
    public string? Method { get; set; }
    public string? Reference { get; set; }

    // Unique per invoice, so a retried request records nothing twice.
    public Guid IdempotencyKey { get; set; }

    // Identity id. Null only for payments backfilled for invoices paid before payment tracking.
    public Guid? RecordedByUserId { get; set; }
    public DateTime CreatedAt { get; set; }

    // The three below are null until the payment is voided.
    public DateTime? VoidedAt { get; set; }
    public Guid? VoidedByUserId { get; set; }
    public string? VoidReason { get; set; }
}
