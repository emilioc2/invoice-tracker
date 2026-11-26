using InvoiceTracker.Application.Common.Models;
using InvoiceTracker.Domain.Entities;

namespace InvoiceTracker.Application.Invoices.Common;

/// <summary>
/// Builds the subject/body for the two letter-format emails this project sends about an invoice:
/// <see cref="Build"/> for the invoice-copy email sent on Send and re-sent (identically) on Resend
/// — shared by <c>SendInvoiceCommandHandler</c> and <c>ResendInvoiceEmailCommandHandler</c> so the
/// two can never drift out of sync — and <see cref="BuildOverdueReminder"/> for the automatic,
/// Kafka-driven overdue reminder sent by <c>OverdueReminderDispatcher</c>. Per requirements.md's
/// "Invoice email delivery"/"Overdue reminder email content" sections, both bodies carry the
/// invoice number, amount, and due date and follow the same greeting/closing conventions — only the
/// framing differs ("here's your invoice" vs. "payment is late") — so keeping both methods in this
/// one file means a future wording change to one can't silently drift from the other. The PDF
/// itself is attached separately by each caller, not built here.
/// </summary>
public static class InvoiceEmailContentBuilder
{
    public static (string Subject, string Body) Build(Invoice invoice, Client client)
    {
        var subject = $"Invoice {invoice.InvoiceNumber}";

        var body =
            $"Dear {client.Name},\n\n" +
            $"Please find attached a copy of invoice {invoice.InvoiceNumber}.\n\n" +
            AmountLines(invoice.Total, invoice.AmountPaid) +
            $"Due date: {invoice.DueDate:yyyy-MM-dd}\n" +
            PaymentDetailsLine(invoice.PaymentDetails) +
            "\nThank you for your business.";

        return (subject, body);
    }

    /// <summary>
    /// Builds the subject/body for the automatic, Kafka-driven overdue reminder.
    /// <c>OverdueNotificationConsumer</c> builds an initial body when it ingests the event;
    /// <c>OverdueReminderDispatcher</c> rebuilds it from current data at each attempt, stores it in
    /// <c>Notification.Message</c> and sends it with the invoice PDF attached. Deliberately structured the same way as <see cref="Build"/> above —
    /// greeting, amount due, due date, closing — but worded for "payment is late", per
    /// requirements.md's "Overdue reminder email content" section.
    ///
    /// Takes primitive fields rather than entities because neither caller loads them.
    /// </summary>
    public static (string Subject, string Body) BuildOverdueReminder(
        string invoiceNumber, string clientName, decimal totalAmount, DateTime dueDate, string? paymentDetails = null,
        decimal amountPaid = 0m)
    {
        var subject = OverdueReminderSubject(invoiceNumber);

        var body =
            $"Dear {clientName},\n\n" +
            $"This is a reminder that invoice {invoiceNumber} is now overdue.\n\n" +
            AmountLines(totalAmount, amountPaid) +
            $"Due date: {dueDate:yyyy-MM-dd}\n" +
            PaymentDetailsLine(paymentDetails) +
            "\nPlease arrange payment as soon as possible. A copy of the invoice is attached for your reference.\n\n" +
            "Thank you.";

        return (subject, body);
    }

    /// <summary>
    /// Exposed on its own because only the body is stored; the subject is derived at send time.
    /// </summary>
    public static string OverdueReminderSubject(string invoiceNumber) => $"Invoice {invoiceNumber} is overdue";

    /// <summary>
    /// "Amount due" while nothing is paid; otherwise the total, what is paid and what is left.
    /// </summary>
    private static string AmountLines(decimal total, decimal amountPaid) =>
        amountPaid > 0
            ? $"Total: {CurrencyFormatter.Format(total)}\n" +
              $"Amount paid: {CurrencyFormatter.Format(amountPaid)}\n" +
              $"Balance due: {CurrencyFormatter.Format(total - amountPaid)}\n"
            : $"Amount due: {CurrencyFormatter.Format(total)}\n";

    /// <summary>
    /// Shared helper for both templates above: a single "Payment details: ..." line, placed with
    /// the other invoice details before the closing line, whenever <paramref name="paymentDetails"/>
    /// is non-empty; an empty string (never adding anything) when it's null/empty, so the body stays
    /// byte-for-byte what it was before this feature — see both callers' use of this inline between
    /// the "Due date" line and the following blank-line/closing paragraph.
    /// </summary>
    private static string PaymentDetailsLine(string? paymentDetails) =>
        string.IsNullOrWhiteSpace(paymentDetails) ? string.Empty : $"Payment details: {paymentDetails}\n";
}
