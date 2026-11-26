using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Infrastructure.Identity;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace InvoiceTracker.Infrastructure.Persistence;

/// <summary>
/// Inherits IdentityDbContext so EF Core also manages the AspNetUsers/AspNetRoles/... tables for
/// the <see cref="ApplicationUser"/> credential store, alongside this project's own Domain
/// entity tables (Businesses, UserBusinessMemberships, Clients, Invoices, ...) configured below.
/// </summary>
public class ApplicationDbContext : IdentityDbContext<ApplicationUser, IdentityRole<Guid>, Guid>, IApplicationDbContext,
    IDataProtectionKeyContext
{
    public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
        : base(options)
    {
    }

    public DbSet<Business> Businesses => Set<Business>();

    // Named "UserBusinessMemberships" (not "Users") — IdentityDbContext's own `Users` property
    // (DbSet<ApplicationUser>, the credential store) is a different, unrelated table from this
    // project's own tenant-scoped UserBusinessMembership entity, so there's no name clash to avoid
    // the way the former "BusinessUsers" name had to.
    public DbSet<UserBusinessMembership> UserBusinessMemberships => Set<UserBusinessMembership>();

    public DbSet<Client> Clients => Set<Client>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceLineItem> InvoiceLineItems => Set<InvoiceLineItem>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<BusinessInvoiceCounter> BusinessInvoiceCounters => Set<BusinessInvoiceCounter>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    // Shared by every API instance, so a password-reset token issued by one is accepted by another.
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    public async Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        return await Database.BeginTransactionAsync(cancellationToken);
    }

    public async Task<int> GetNextInvoiceNumberAsync(Guid businessId, CancellationToken cancellationToken = default)
    {
        // Single atomic upsert: bootstraps the business's first counter row (LastNumber = 1) on
        // its first-ever invoice, or increments the existing row on every call after — one round
        // trip, no separate "create the counter row at registration" step, and no app-level
        // row-locking code. Postgres's own ON CONFLICT handling serializes concurrent callers for
        // the same BusinessId, which is what keeps this race-safe under concurrent invoice
        // creation (see CreateInvoiceCommandHandler, which calls this inside the same transaction
        // as the invoice insert).
        var results = await Database.SqlQuery<int>(
            $"""
             INSERT INTO "BusinessInvoiceCounters" ("BusinessId", "LastNumber") VALUES ({businessId}, 1)
             ON CONFLICT ("BusinessId") DO UPDATE SET "LastNumber" = "BusinessInvoiceCounters"."LastNumber" + 1
             RETURNING "LastNumber"
             """).ToListAsync(cancellationToken);

        return results.Single();
    }

    // Nothing is composed over either claim query, so EF sends the SQL as written and FOR UPDATE
    // applies to the statement itself.

    public Task<List<Invoice>> ClaimOverdueInvoicesAsync(
        DateTime dueBefore, int batchSize, CancellationToken cancellationToken = default)
    {
        // xmin is a system column, which * omits; it populates the concurrency token. Status and
        // ArchivedAt are literals so the planner can match the partial index on DueDate.
        return Invoices
            .FromSql(
                $"""
                 SELECT *, xmin FROM "Invoices"
                 WHERE "Status" IN ('Unpaid', 'PartiallyPaid') AND "ArchivedAt" IS NULL AND "DueDate" < {dueBefore}
                 ORDER BY "DueDate"
                 LIMIT {batchSize}
                 FOR UPDATE SKIP LOCKED
                 """)
            .ToListAsync(cancellationToken);
    }

    public Task<List<OutboxMessage>> ClaimOutboxMessagesAsync(
        DateTime now, int batchSize, CancellationToken cancellationToken = default)
    {
        return OutboxMessages
            .FromSql(
                $"""
                 SELECT * FROM "OutboxMessages"
                 WHERE "ProcessedAt" IS NULL AND ("NextAttemptAt" IS NULL OR "NextAttemptAt" <= {now})
                 ORDER BY "OccurredAt"
                 LIMIT {batchSize}
                 FOR UPDATE SKIP LOCKED
                 """)
            .ToListAsync(cancellationToken);
    }

    public async Task<Notification?> ClaimNextDueReminderAsync(
        DateTime now, DateTime leaseUntil, int maxAttempts, CancellationToken cancellationToken = default)
    {
        // One statement, so selecting and claiming are atomic and (with no ambient transaction)
        // committed on return. SKIP LOCKED passes over a row another claim holds. The scalar
        // subquery is evaluated once, so at most one row is updated.
        var claimed = await Notifications
            .FromSql(
                $"""
                 UPDATE "Notifications"
                 SET "Status" = {nameof(NotificationStatus.Pending)},
                     "LockedUntil" = {leaseUntil},
                     "AttemptCount" = "AttemptCount" + 1
                 WHERE "Id" = (
                     SELECT "Id" FROM "Notifications"
                     WHERE "NotificationType" = {nameof(NotificationType.OverdueReminder)}
                       AND "Status" IN ({nameof(NotificationStatus.Pending)}, {nameof(NotificationStatus.Failed)})
                       AND "NextAttemptAt" IS NOT NULL
                       AND "NextAttemptAt" <= {now}
                       AND ("LockedUntil" IS NULL OR "LockedUntil" < {now})
                       AND "AttemptCount" < {maxAttempts}
                     ORDER BY "NextAttemptAt"
                     LIMIT 1
                     FOR UPDATE SKIP LOCKED)
                 RETURNING *
                 """)
            .AsNoTracking()
            .ToListAsync(cancellationToken);

        return claimed.SingleOrDefault();
    }

    public async Task<bool> TryUpdateReminderMessageAsync(
        Guid notificationId,
        int claimedAttemptCount,
        string message,
        CancellationToken cancellationToken = default)
    {
        var updated = await Notifications
            .Where(n => n.Id == notificationId
                && n.Status != NotificationStatus.Sent
                && n.AttemptCount == claimedAttemptCount)
            .ExecuteUpdateAsync(setters => setters.SetProperty(n => n.Message, message), cancellationToken);

        return updated > 0;
    }

    public async Task<bool> TryRecordReminderOutcomeAsync(
        Guid notificationId,
        int claimedAttemptCount,
        NotificationStatus status,
        DateTime? sentAt,
        DateTime? nextAttemptAt,
        CancellationToken cancellationToken = default)
    {
        var updated = await Notifications
            .Where(n => n.Id == notificationId
                && n.Status != NotificationStatus.Sent
                && n.AttemptCount == claimedAttemptCount)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(n => n.Status, status)
                    .SetProperty(n => n.SentAt, sentAt)
                    .SetProperty(n => n.NextAttemptAt, nextAttemptAt)
                    .SetProperty(n => n.LockedUntil, (DateTime?)null),
                cancellationToken);

        return updated > 0;
    }

    public Task<int> FailExpiredFinalReminderAttemptsAsync(
        DateTime now, int maxAttempts, CancellationToken cancellationToken = default)
    {
        return Notifications
            .Where(n => n.NotificationType == NotificationType.OverdueReminder
                && n.Status == NotificationStatus.Pending
                && n.LockedUntil < now
                && n.AttemptCount >= maxAttempts)
            .ExecuteUpdateAsync(
                setters => setters
                    .SetProperty(n => n.Status, NotificationStatus.Failed)
                    .SetProperty(n => n.NextAttemptAt, (DateTime?)null)
                    .SetProperty(n => n.LockedUntil, (DateTime?)null),
                cancellationToken);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ApplicationDbContext).Assembly);

        // ApplicationUser's one extra property beyond the stock IdentityUser<Guid> shape — see
        // ApplicationUser's own doc comment for why MustChangePassword lives on the identity
        // rather than on UserBusinessMembership.
        modelBuilder.Entity<ApplicationUser>(b =>
        {
            b.Property(u => u.MustChangePassword)
                .IsRequired()
                .HasDefaultValue(false);
        });
    }
}
