using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace InvoiceTracker.Application.Common.Interfaces;

/// <summary>
/// Narrow, Application-facing view of the EF Core <c>ApplicationDbContext</c> (which lives in
/// Infrastructure, alongside EF Core itself). Exposing this interface — rather than the concrete
/// DbContext type — keeps the inward-only Clean Architecture dependency rule intact while still
/// letting handlers query/persist domain entities and, where needed (e.g. Register's
/// multi-row-plus-Identity sequence), control a transaction explicitly.
/// </summary>
public interface IApplicationDbContext
{
    DbSet<Business> Businesses { get; }

    /// <summary>
    /// The tenant-scoped <see cref="InvoiceTracker.Domain.Entities.UserBusinessMembership"/> rows
    /// — one per (identity, business) pair. The underlying DbContext also inherits ASP.NET Core
    /// Identity's own <c>Users</c> property for the unrelated <c>ApplicationUser</c>
    /// credential-store rows, but "UserBusinessMemberships" doesn't clash with that name the way
    /// the former "Users"/"BusinessUsers" pairing did.
    /// </summary>
    DbSet<UserBusinessMembership> UserBusinessMemberships { get; }

    DbSet<Client> Clients { get; }

    DbSet<Invoice> Invoices { get; }

    DbSet<InvoiceLineItem> InvoiceLineItems { get; }

    DbSet<Payment> Payments { get; }

    DbSet<BusinessInvoiceCounter> BusinessInvoiceCounters { get; }

    DbSet<Notification> Notifications { get; }

    DbSet<OutboxMessage> OutboxMessages { get; }

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);

    Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically bootstraps (first call for a business) or increments (every call after) that
    /// business's <see cref="BusinessInvoiceCounter"/> row via a single `INSERT ... ON CONFLICT DO
    /// UPDATE ... RETURNING` statement, and returns the resulting number. Race-safe under
    /// concurrent callers for the same business — Postgres's own `ON CONFLICT` row-level locking
    /// does the work, with no separate SELECT-then-UPDATE round trip for a concurrent request to
    /// interleave with. Must be called inside the same transaction as the invoice insert it backs,
    /// so numbering and invoice creation commit (or roll back) together.
    /// </summary>
    Task<int> GetNextInvoiceNumberAsync(Guid businessId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Locks and returns up to <paramref name="batchSize"/> unarchived Unpaid or PartiallyPaid invoices, across all
    /// businesses, due before <paramref name="dueBefore"/>. Rows locked by another transaction are
    /// skipped rather than waited on. Must be called inside a transaction, which holds the locks.
    /// The results are tracked and carry their concurrency token.
    /// </summary>
    Task<List<Invoice>> ClaimOverdueInvoicesAsync(
        DateTime dueBefore, int batchSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// Locks and returns up to <paramref name="batchSize"/> unpublished outbox messages that are due
    /// an attempt at <paramref name="now"/>, oldest first. Rows locked by another transaction are
    /// skipped rather than waited on. Must be called inside a transaction, which holds the locks.
    /// The results are tracked.
    /// </summary>
    Task<List<OutboxMessage>> ClaimOutboxMessagesAsync(
        DateTime now, int batchSize, CancellationToken cancellationToken = default);

    /// <summary>
    /// Atomically claims the overdue reminder that has been due longest, or returns null if none is
    /// due. Claiming sets the row to Pending, leases it until <paramref name="leaseUntil"/> and
    /// increments its attempt count. Concurrent callers never receive the same row, and a row
    /// another caller is claiming is skipped rather than waited on. Outside an explicit
    /// transaction the claim is committed when this returns. The result is not tracked.
    /// </summary>
    Task<Notification?> ClaimNextDueReminderAsync(
        DateTime now, DateTime leaseUntil, int maxAttempts, CancellationToken cancellationToken = default);

    /// <summary>
    /// Stores the body a claimed attempt is about to send, but only if the row is not Sent and its
    /// attempt count still equals <paramref name="claimedAttemptCount"/>. Returns false, changing
    /// nothing, otherwise.
    /// </summary>
    Task<bool> TryUpdateReminderMessageAsync(
        Guid notificationId,
        int claimedAttemptCount,
        string message,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Records a claimed attempt's outcome and releases the lease, but only if the row is not Sent
    /// and its attempt count still equals <paramref name="claimedAttemptCount"/>. Returns false,
    /// changing nothing, otherwise.
    /// </summary>
    Task<bool> TryRecordReminderOutcomeAsync(
        Guid notificationId,
        int claimedAttemptCount,
        NotificationStatus status,
        DateTime? sentAt,
        DateTime? nextAttemptAt,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Closes out (Failed, no further attempts) Pending overdue reminders whose lease expired with
    /// all attempts used, i.e. the process stopped during the final attempt. Returns the row count.
    /// </summary>
    Task<int> FailExpiredFinalReminderAttemptsAsync(
        DateTime now, int maxAttempts, CancellationToken cancellationToken = default);
}
