using InvoiceTracker.Domain.Common;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Domain.Exceptions;

namespace InvoiceTracker.Domain.Entities;

public class Invoice : ITenantScopedEntity
{
    public Guid Id { get; set; }
    public Guid BusinessId { get; set; }
    public Guid ClientId { get; set; }
    public string InvoiceNumber { get; set; } = string.Empty;
    public DateTime CreatedAtDate { get; set; }

    // null while Draft; set automatically (and becomes immutable) the moment
    // the invoice is sent (Draft -> Unpaid). Never directly editable via PUT.
    public DateTime? IssueDate { get; set; }
    public DateTime DueDate { get; set; }

    // Private setter: every status change must go through TransitionTo below, which is the one
    // place the status workflow's legality rules live (see architecture.md's
    // "Domain invariants: centralized status transitions"). Starts at Draft, matching every
    // invoice's actual starting state (CreateInvoiceCommandHandler relies on this default rather
    // than assigning it explicitly, since it can no longer set it from outside the class).
    public InvoiceStatus Status { get; private set; } = InvoiceStatus.Draft;
    public decimal Subtotal { get; set; }
    public decimal TaxRate { get; set; }
    public decimal TaxAmount { get; set; }
    public decimal Total { get; set; }

    // Stored sum of the non-voided payments, kept in step by the record/void/mark-paid handlers.
    public decimal AmountPaid { get; set; }

    // Derived, never stored.
    public decimal BalanceDue => Total - AmountPaid;
    public string? Notes { get; set; }

    // Nullable free-text, mirroring Business.PaymentDetails: populated from the business's
    // current PaymentDetails value at creation time unless the create request supplies an
    // explicit override — a one-time snapshot, not a live reference (see architecture.md's
    // "Business payment details"). Editable only while the invoice is still Draft, identical to
    // the edit-lock rule that already governs line items/due date/client.
    public string? PaymentDetails { get; set; }
    public DateTime LastModifiedDate { get; set; }

    // null = active, non-null = archived. Never hard-deleted.
    public DateTime? ArchivedAt { get; set; }

    public ICollection<InvoiceLineItem> LineItems { get; set; } = new List<InvoiceLineItem>();

    public ICollection<Payment> Payments { get; set; } = new List<Payment>();

    /// <summary>Whether the status allows money to be recorded. Archiving is checked separately.</summary>
    public bool CanTakePayment() =>
        Status is InvoiceStatus.Unpaid or InvoiceStatus.PartiallyPaid or InvoiceStatus.Overdue;

    /// <summary>
    /// A due date before this instant (00:00 UTC on the current UTC date) has fully passed. The
    /// overdue scanner and the status chosen after voiding a payment must agree, so both use this.
    /// .Date preserves Kind = Utc, which Npgsql requires for timestamptz.
    /// </summary>
    public static DateTime OverdueCutoff(DateTime utcNow) => utcNow.Date;

    /// <summary>
    /// The single place the invoice status workflow's legal transitions are encoded (per
    /// requirements.md's "Status workflow"; Cancelled is terminal). Every caller that changes
    /// <see cref="Status"/> must call this. Throws <see cref="InvalidInvoiceStatusTransitionException"/>
    /// for any other transition, including a no-op "transition" to the current status, and for
    /// cancelling an invoice with money recorded against it.
    ///
    /// This only says which status changes exist, not which operation may make them: Unpaid and
    /// Overdue are reachable from several statuses, so e.g. sending must check for Draft itself.
    /// </summary>
    public void TransitionTo(InvoiceStatus target)
    {
        var isLegal = (Status, target) switch
        {
            (InvoiceStatus.Draft, InvoiceStatus.Unpaid) => true,
            (InvoiceStatus.Draft, InvoiceStatus.Cancelled) => true,
            (InvoiceStatus.Unpaid, InvoiceStatus.PartiallyPaid) => true,
            (InvoiceStatus.Unpaid, InvoiceStatus.Overdue) => true,
            (InvoiceStatus.Unpaid, InvoiceStatus.Paid) => true,
            (InvoiceStatus.Unpaid, InvoiceStatus.Cancelled) => AmountPaid <= 0,
            (InvoiceStatus.PartiallyPaid, InvoiceStatus.Unpaid) => true,
            (InvoiceStatus.PartiallyPaid, InvoiceStatus.Overdue) => true,
            (InvoiceStatus.PartiallyPaid, InvoiceStatus.Paid) => true,
            (InvoiceStatus.Overdue, InvoiceStatus.Paid) => true,
            (InvoiceStatus.Overdue, InvoiceStatus.Cancelled) => AmountPaid <= 0,
            // Reached only by voiding a payment.
            (InvoiceStatus.Paid, InvoiceStatus.Unpaid) => true,
            (InvoiceStatus.Paid, InvoiceStatus.PartiallyPaid) => true,
            (InvoiceStatus.Paid, InvoiceStatus.Overdue) => true,
            _ => false
        };

        if (!isLegal)
        {
            throw new InvalidInvoiceStatusTransitionException(Status, target);
        }

        Status = target;
    }
}
