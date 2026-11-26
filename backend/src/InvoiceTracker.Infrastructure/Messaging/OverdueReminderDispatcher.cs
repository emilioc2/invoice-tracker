using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Application.Common.Models;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace InvoiceTracker.Infrastructure.Messaging;

/// <summary>
/// Delivers the overdue reminders that <see cref="OverdueNotificationConsumer"/> records, with
/// bounded retry. A system-level background job across all businesses: each row's business is
/// resolved from its invoice, not from <c>ICurrentUserService</c>.
///
/// A row is claimed (Pending, leased, attempt counted) and that claim committed before anything is
/// sent. The claim cannot tell whether a crashed attempt reached the provider; the idempotency key
/// is what protects a retry from sending a duplicate, for as long as the provider keeps it (24 h).
/// </summary>
public class OverdueReminderDispatcher : BackgroundService
{
    private const int MaxAttempts = 5;

    private static readonly TimeSpan Lease = TimeSpan.FromMinutes(5);

    // Delay after failed attempt 1, 2, 3, 4. The fifth failure is final.
    private static readonly TimeSpan[] RetryDelays =
    {
        TimeSpan.FromMinutes(1),
        TimeSpan.FromMinutes(5),
        TimeSpan.FromMinutes(30),
        TimeSpan.FromHours(2)
    };

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<OverdueReminderDispatcher> _logger;
    private readonly TimeSpan _interval;
    private readonly TimeProvider _timeProvider;

    public OverdueReminderDispatcher(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        ILogger<OverdueReminderDispatcher> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;

        var seconds = configuration.GetValue<int?>("Reminders:DispatchIntervalSeconds") ?? 15;
        _interval = TimeSpan.FromSeconds(seconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await DispatchAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Overdue reminder dispatch failed; will retry next tick.");
            }

            try
            {
                await Task.Delay(_interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    /// <summary>
    /// One pass: closes out abandoned final attempts, then claims and attempts due reminders one at a
    /// time until none is left. Claiming singly means each lease only has to cover its own attempt.
    /// </summary>
    private async Task DispatchAsync(CancellationToken cancellationToken)
    {
        using (var scope = _scopeFactory.CreateScope())
        {
            var dbContext = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            await dbContext.FailExpiredFinalReminderAttemptsAsync(UtcNow, MaxAttempts, cancellationToken);
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            using var scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();

            var now = UtcNow;
            var claim = await dbContext.ClaimNextDueReminderAsync(now, now + Lease, MaxAttempts, cancellationToken);
            if (claim is null)
            {
                return;
            }

            await AttemptAsync(scope.ServiceProvider, dbContext, claim, cancellationToken);
        }
    }

    private async Task AttemptAsync(
        IServiceProvider services,
        IApplicationDbContext dbContext,
        Notification claim,
        CancellationToken cancellationToken)
    {
        var status = NotificationStatus.Failed;
        DateTime? sentAt = null;
        DateTime? nextAttemptAt = null;

        try
        {
            if (await TrySendAsync(services, dbContext, claim, cancellationToken))
            {
                status = NotificationStatus.Sent;
                sentAt = UtcNow;
            }
        }
        catch (IdempotencyKeyReusedException ex)
        {
            _logger.LogError(
                ex,
                "Reminder {NotificationId} for invoice {InvoiceId}: its idempotency key was already used with " +
                "different content. Not retrying, so that a possible duplicate is not sent.",
                claim.Id, claim.InvoiceId);
        }
        // A shutdown is not a failed attempt: the row stays Pending and is reclaimed when the lease
        // expires. A provider timeout also surfaces as cancellation, but not of this token.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            if (claim.AttemptCount < MaxAttempts)
            {
                nextAttemptAt = UtcNow + RetryDelays[claim.AttemptCount - 1];
            }

            _logger.LogError(
                ex,
                "Failed to send overdue notification email for invoice {InvoiceId} (attempt {Attempt} of {MaxAttempts}).",
                claim.InvoiceId, claim.AttemptCount, MaxAttempts);
        }

        // Not cancellable: once the provider has answered, record the answer even if stopping.
        var recorded = await dbContext.TryRecordReminderOutcomeAsync(
            claim.Id, claim.AttemptCount, status, sentAt, nextAttemptAt, CancellationToken.None);

        if (!recorded)
        {
            _logger.LogWarning(
                "Outcome {Status} of attempt {Attempt} for reminder {NotificationId} was superseded; not recorded.",
                status, claim.AttemptCount, claim.Id);
        }
    }

    /// <summary>
    /// Returns false if nothing was sent because the invoice is no longer owed or this attempt's
    /// claim has been superseded; throws if the attempt fails.
    /// </summary>
    private async Task<bool> TrySendAsync(
        IServiceProvider services,
        IApplicationDbContext dbContext,
        Notification claim,
        CancellationToken cancellationToken)
    {
        var invoice = await (
            from i in dbContext.Invoices
            join c in dbContext.Clients on new { i.ClientId, i.BusinessId } equals new { ClientId = c.Id, c.BusinessId }
            where i.Id == claim.InvoiceId
            select new
            {
                i.BusinessId,
                i.Status,
                i.ArchivedAt,
                i.InvoiceNumber,
                i.Total,
                i.AmountPaid,
                i.DueDate,
                i.PaymentDetails,
                ClientName = c.Name,
                ClientEmail = c.Email
            })
            .FirstOrDefaultAsync(cancellationToken);

        if (invoice is null || invoice.Status != InvoiceStatus.Overdue || invoice.ArchivedAt is not null)
        {
            _logger.LogInformation(
                "Invoice {InvoiceId} is no longer owed; reminder {NotificationId} will not be sent.",
                claim.InvoiceId, claim.Id);
            return false;
        }

        var pdfService = services.GetRequiredService<IInvoicePdfService>();
        var emailSender = services.GetRequiredService<IEmailSender>();

        var pdf = await pdfService.GenerateAsync(claim.InvoiceId, invoice.BusinessId, cancellationToken);

        // Body and key come from the one read above, so they always agree on the balance.
        var (subject, body) = InvoiceEmailContentBuilder.BuildOverdueReminder(
            invoice.InvoiceNumber,
            invoice.ClientName,
            invoice.Total,
            invoice.DueDate,
            invoice.PaymentDetails,
            invoice.AmountPaid);

        // Stored before sending, so Message records what was last attempted.
        if (!await dbContext.TryUpdateReminderMessageAsync(claim.Id, claim.AttemptCount, body, cancellationToken))
        {
            return false;
        }

        await emailSender.SendAsync(
            invoice.ClientEmail,
            subject,
            body,
            new[] { new EmailAttachment($"{pdf.InvoiceNumber}.pdf", pdf.Content, "application/pdf") },
            cancellationToken,
            IdempotencyKey(claim.SourceEventId, invoice.ClientEmail, invoice.Total - invoice.AmountPaid));

        return true;
    }

    // The recipient and balance are part of the key so that a corrected client email address, or a
    // payment received between attempts, is a new request rather than a reuse of the old key with a
    // different payload. Stable across processes and restarts.
    private static string IdempotencyKey(Guid sourceEventId, string recipient, decimal balanceDue)
    {
        var content = $"{recipient}\n{balanceDue.ToString("F2", CultureInfo.InvariantCulture)}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)), 0, 8).ToLowerInvariant();
        return $"overdue-reminder/{sourceEventId}/{hash}";
    }
}
