using InvoiceTracker.Domain.Enums;

namespace InvoiceTracker.Domain.Entities;

public class Notification
{
    public Guid Id { get; set; }
    public Guid InvoiceId { get; set; }
    public NotificationStatus Status { get; set; } = NotificationStatus.Pending;

    // OverdueReminder (automatic, Kafka overdue pipeline) or InvoiceSent (manual Send/Resend).
    // See architecture.md's "Invoice send/resend email delivery" section.
    public NotificationType NotificationType { get; set; }
    public DateTime? SentAt { get; set; }
    public string Channel { get; set; } = string.Empty;
    public string Message { get; set; } = string.Empty;

    // Unique identifier of what triggered this notification: the Kafka event's id for an overdue
    // reminder (checked at ingest so one event yields one row), a fresh Guid for a manual send.
    public Guid SourceEventId { get; set; }

    // The three below drive automatic retry of overdue reminders (OverdueReminderDispatcher).
    // InvoiceSent rows keep their defaults and are never retried automatically.

    // Delivery attempts claimed so far.
    public int AttemptCount { get; set; }

    // Earliest time of the next automatic attempt; null means no automatic attempt will follow.
    public DateTime? NextAttemptAt { get; set; }

    // Expiry of the current claim on this row (the lease); null when unclaimed.
    public DateTime? LockedUntil { get; set; }
}
