using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace InvoiceTracker.UnitTests.TestSupport;

/// <summary>
/// A minimal, test-only <see cref="IApplicationDbContext"/> implementation backed by EF Core's
/// in-memory provider, per architecture.md's test-plan guidance to exercise this kind of logic
/// "using EF Core's in-memory provider ... rather than mocking DbContext directly."
///
/// The in-memory provider doesn't support real relational transactions (<c>Database.BeginTransactionAsync</c>
/// throws against it), so <see cref="BeginTransactionAsync"/> here returns a no-op
/// <see cref="IDbContextTransaction"/> instead — the production <c>ApplicationDbContext</c> still
/// delegates to a real Postgres transaction; this fake only needs to satisfy the interface contract
/// so the code under test (which calls BeginTransactionAsync/CommitAsync) runs unmodified.
/// </summary>
public class TestApplicationDbContext : DbContext, IApplicationDbContext
{
    private readonly TestDbProbe? _probe;

    public TestApplicationDbContext(DbContextOptions<TestApplicationDbContext> options, TestDbProbe? probe = null)
        : base(options)
    {
        _probe = probe;
    }

    public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        _probe?.BeforeSave?.Invoke();
        return base.SaveChangesAsync(cancellationToken);
    }

    public DbSet<Business> Businesses => Set<Business>();
    public DbSet<UserBusinessMembership> UserBusinessMemberships => Set<UserBusinessMembership>();
    public DbSet<Client> Clients => Set<Client>();
    public DbSet<Invoice> Invoices => Set<Invoice>();
    public DbSet<InvoiceLineItem> InvoiceLineItems => Set<InvoiceLineItem>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<BusinessInvoiceCounter> BusinessInvoiceCounters => Set<BusinessInvoiceCounter>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();

    public Task<IDbContextTransaction> BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        return Task.FromResult<IDbContextTransaction>(new NoOpDbContextTransaction(() =>
        {
            if (_probe is not null)
            {
                _probe.Commits++;
            }
        }));
    }

    // The two claims below stand in for the production FOR UPDATE SKIP LOCKED statements with plain
    // LINQ. They lock nothing; the real SQL is covered by the integration tests.
    public Task<List<Invoice>> ClaimOverdueInvoicesAsync(
        DateTime dueBefore, int batchSize, CancellationToken cancellationToken = default)
    {
        _probe?.ClaimBatchSizes.Add(batchSize);
        return Invoices
            .Where(i => (i.Status == InvoiceStatus.Unpaid || i.Status == InvoiceStatus.PartiallyPaid)
                && i.ArchivedAt == null && i.DueDate < dueBefore)
            .OrderBy(i => i.DueDate)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    public Task<List<OutboxMessage>> ClaimOutboxMessagesAsync(
        DateTime now, int batchSize, CancellationToken cancellationToken = default)
    {
        _probe?.ClaimBatchSizes.Add(batchSize);
        return OutboxMessages
            .Where(m => m.ProcessedAt == null && (m.NextAttemptAt == null || m.NextAttemptAt <= now))
            .OrderBy(m => m.OccurredAt)
            .Take(batchSize)
            .ToListAsync(cancellationToken);
    }

    /// <summary>
    /// The production implementation (<c>ApplicationDbContext.GetNextInvoiceNumberAsync</c>) uses a
    /// Postgres-specific raw-SQL atomic upsert (<c>INSERT ... ON CONFLICT ... RETURNING</c>) to stay
    /// race-safe under concurrent invoice creation — EF Core's in-memory provider doesn't support
    /// that SQL, and per architecture.md's test plan, concurrency-safety itself is integration-test
    /// territory, not unit. This fake re-implements just the per-business sequencing semantics
    /// (first call for a business starts at 1, each subsequent call increments by 1) via plain LINQ
    /// so handler-level unit tests (e.g. <c>CreateInvoiceCommandHandler</c>'s numbering/formatting
    /// logic) can exercise the "INV-0001 -> INV-0002" behavior without needing a real Postgres.
    /// </summary>
    public async Task<int> GetNextInvoiceNumberAsync(Guid businessId, CancellationToken cancellationToken = default)
    {
        var counter = await BusinessInvoiceCounters.SingleOrDefaultAsync(c => c.BusinessId == businessId, cancellationToken);
        if (counter is null)
        {
            counter = new BusinessInvoiceCounter { BusinessId = businessId, LastNumber = 1 };
            BusinessInvoiceCounters.Add(counter);
        }
        else
        {
            counter.LastNumber += 1;
        }

        await SaveChangesAsync(cancellationToken);
        return counter.LastNumber;
    }

    // The three reminder methods below stand in for the production Postgres statements with plain
    // LINQ. They have no locking or atomicity; the real SQL is covered by the integration tests.
    public async Task<Notification?> ClaimNextDueReminderAsync(
        DateTime now, DateTime leaseUntil, int maxAttempts, CancellationToken cancellationToken = default)
    {
        var row = await Notifications
            .Where(n => n.NotificationType == NotificationType.OverdueReminder
                && (n.Status == NotificationStatus.Pending || n.Status == NotificationStatus.Failed)
                && n.NextAttemptAt != null && n.NextAttemptAt <= now
                && (n.LockedUntil == null || n.LockedUntil < now)
                && n.AttemptCount < maxAttempts)
            .OrderBy(n => n.NextAttemptAt)
            .FirstOrDefaultAsync(cancellationToken);

        if (row is null)
        {
            return null;
        }

        row.Status = NotificationStatus.Pending;
        row.LockedUntil = leaseUntil;
        row.AttemptCount++;
        await SaveChangesAsync(cancellationToken);
        Entry(row).State = EntityState.Detached;
        return row;
    }

    public async Task<bool> TryUpdateReminderMessageAsync(
        Guid notificationId,
        int claimedAttemptCount,
        string message,
        CancellationToken cancellationToken = default)
    {
        var row = await Notifications.FirstOrDefaultAsync(
            n => n.Id == notificationId
                && n.Status != NotificationStatus.Sent
                && n.AttemptCount == claimedAttemptCount,
            cancellationToken);

        if (row is null)
        {
            return false;
        }

        row.Message = message;
        await SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<bool> TryRecordReminderOutcomeAsync(
        Guid notificationId,
        int claimedAttemptCount,
        NotificationStatus status,
        DateTime? sentAt,
        DateTime? nextAttemptAt,
        CancellationToken cancellationToken = default)
    {
        var row = await Notifications.FirstOrDefaultAsync(
            n => n.Id == notificationId
                && n.Status != NotificationStatus.Sent
                && n.AttemptCount == claimedAttemptCount,
            cancellationToken);

        if (row is null)
        {
            return false;
        }

        row.Status = status;
        row.SentAt = sentAt;
        row.NextAttemptAt = nextAttemptAt;
        row.LockedUntil = null;
        await SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<int> FailExpiredFinalReminderAttemptsAsync(
        DateTime now, int maxAttempts, CancellationToken cancellationToken = default)
    {
        var rows = await Notifications
            .Where(n => n.NotificationType == NotificationType.OverdueReminder
                && n.Status == NotificationStatus.Pending
                && n.LockedUntil < now
                && n.AttemptCount >= maxAttempts)
            .ToListAsync(cancellationToken);

        foreach (var row in rows)
        {
            row.Status = NotificationStatus.Failed;
            row.NextAttemptAt = null;
            row.LockedUntil = null;
        }

        await SaveChangesAsync(cancellationToken);
        return rows.Count;
    }

    /// <summary>
    /// Convenience factory for tests that just need a standalone in-memory context (handler tests
    /// that construct their own <see cref="IApplicationDbContext"/> directly, as opposed to the
    /// Kafka BackgroundServices tests which go through <see cref="ScopeFactoryHelper"/>).
    /// </summary>
    public static TestApplicationDbContext Create()
    {
        var options = new DbContextOptionsBuilder<TestApplicationDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        return new TestApplicationDbContext(options);
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);

        modelBuilder.Entity<BusinessInvoiceCounter>().HasKey(c => c.BusinessId);
        modelBuilder.Entity<Invoice>().HasMany(i => i.LineItems).WithOne(li => li.Invoice!).HasForeignKey(li => li.InvoiceId);
    }
}

/// <summary>
/// Register as a singleton to observe claims and commits, or to make a save fail.
/// </summary>
public sealed class TestDbProbe
{
    public List<int> ClaimBatchSizes { get; } = new();

    public int Commits { get; set; }

    public Action? BeforeSave { get; set; }
}

/// <summary>
/// No-op stand-in for <see cref="IDbContextTransaction"/> used only by <see cref="TestApplicationDbContext"/>
/// — EF Core's in-memory provider has no real transaction to begin/commit/roll back.
/// </summary>
internal sealed class NoOpDbContextTransaction(Action? onCommit = null) : IDbContextTransaction
{
    public Guid TransactionId { get; } = Guid.NewGuid();

    public void Commit() => onCommit?.Invoke();

    public void Rollback()
    {
    }

    public Task CommitAsync(CancellationToken cancellationToken = default)
    {
        onCommit?.Invoke();
        return Task.CompletedTask;
    }

    public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

    public void Dispose()
    {
    }

    public ValueTask DisposeAsync() => ValueTask.CompletedTask;
}
