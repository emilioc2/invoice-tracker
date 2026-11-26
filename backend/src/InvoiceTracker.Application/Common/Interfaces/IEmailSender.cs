using InvoiceTracker.Application.Common.Models;

namespace InvoiceTracker.Application.Common.Interfaces;

/// <summary>
/// Generic outbound email port. The concrete adapter (Resend, or a no-op placeholder
/// used when no API key is configured) lives in Infrastructure — the Application layer only
/// depends on this shape.
///
/// <paramref name="attachments"/> is required (not optional/defaulted) deliberately: this is a
/// breaking change to an existing interface, and every call site should have to make an explicit
/// choice (<c>Array.Empty&lt;EmailAttachment&gt;()</c> for "no attachment") rather than silently
/// inheriting a default. A failed send is signalled by throwing — never by returning
/// <c>false</c> — so callers wrap this in try/catch to decide Sent vs Failed.
///
/// <c>idempotencyKey</c> (only <c>OverdueReminderDispatcher</c> passes one) asks the provider not to
/// send twice for the same key. If the provider rejects the key because it was already used with a
/// different payload, <see cref="Exceptions.IdempotencyKeyReusedException"/> is thrown.
/// </summary>
public interface IEmailSender
{
    Task SendAsync(
        string to,
        string subject,
        string body,
        IReadOnlyList<EmailAttachment> attachments,
        CancellationToken cancellationToken = default,
        string? idempotencyKey = null);
}
