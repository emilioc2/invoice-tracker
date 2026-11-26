using System.Globalization;
using FluentAssertions;
using InvoiceTracker.Api.BackgroundServices;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace InvoiceTracker.UnitTests.Kafka;

/// <summary>
/// Unit tests for <see cref="OverdueInvoiceScannerService"/> per architecture.md's test plan:
/// overdue detection edge cases (the 00:00 UTC cutoff: due yesterday vs. due today) and idempotent re-processing
/// (an invoice already flipped to Overdue is never re-selected/re-queued on a later pass). Exercised
/// against EF Core's in-memory provider (no real Postgres), via the private <c>ScanAsync</c> method
/// — see <see cref="PrivateMethodInvoker"/>.
/// </summary>
public class OverdueInvoiceScannerServiceTests
{
    // A fixed mid-afternoon instant for the cutoff tests, so "earlier today" is also earlier than
    // "now" and no test depends on when the suite happens to run.
    private static readonly DateTimeOffset FixedNow = new(2026, 3, 15, 14, 30, 0, TimeSpan.Zero);

    private sealed class SettableTimeProvider : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = FixedNow;

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private static DateTime Utc(string value) =>
        DateTimeOffset.Parse(value, CultureInfo.InvariantCulture).UtcDateTime;

    private static OverdueInvoiceScannerService CreateScanner(
        IServiceScopeFactory scopeFactory,
        TimeProvider? timeProvider = null)
    {
        var configuration = new ConfigurationBuilder().Build();
        return new OverdueInvoiceScannerService(
            scopeFactory,
            configuration,
            NullLogger<OverdueInvoiceScannerService>.Instance,
            timeProvider);
    }

    private static async Task ScanAsync(OverdueInvoiceScannerService scanner)
    {
        await PrivateMethodInvoker.InvokeAsync(scanner, "ScanAsync", CancellationToken.None);
    }

    private static (Business business, Client client) SeedBusinessAndClient(IApplicationDbContext db)
    {
        var business = new Business { Id = Guid.NewGuid(), Name = "Acme Co", Email = "acme@example.com" };
        var client = new Client
        {
            Id = Guid.NewGuid(),
            BusinessId = business.Id,
            Name = "Wayne Enterprises",
            Email = "billing@wayne.example",
            Phone = "555-1234",
            Address = "1 Wayne Way",
            CreatedAtDate = DateTime.UtcNow,
            LastModifiedDate = DateTime.UtcNow
        };
        db.Businesses.Add(business);
        db.Clients.Add(client);
        return (business, client);
    }

    private static Invoice MakeInvoice(Guid businessId, Guid clientId, InvoiceStatus status, DateTime dueDate)
    {
        var invoice = new Invoice
        {
            Id = Guid.NewGuid(),
            BusinessId = businessId,
            ClientId = clientId,
            InvoiceNumber = "INV-0001",
            CreatedAtDate = DateTime.UtcNow.AddDays(-10),
            IssueDate = DateTime.UtcNow.AddDays(-10),
            DueDate = dueDate,
            Subtotal = 1000m,
            TaxRate = 0m,
            TaxAmount = 0m,
            Total = 1000m,
            LastModifiedDate = DateTime.UtcNow.AddDays(-10)
        };

        // Status's setter is private (see Invoice.TransitionTo) — fast-forward from the default
        // Draft to the requested starting status via legal transitions only.
        if (status != InvoiceStatus.Draft)
        {
            invoice.TransitionTo(InvoiceStatus.Unpaid);
            if (status != InvoiceStatus.Unpaid)
            {
                invoice.TransitionTo(status);
            }
        }

        return invoice;
    }

    [Fact]
    public async Task UnpaidInvoiceDueYesterday_FlipsToOverdue_AndWritesOutboxEntry()
    {
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory();

        Guid invoiceId;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var (business, client) = SeedBusinessAndClient(db);
            var invoice = MakeInvoice(business.Id, client.Id, InvoiceStatus.Unpaid, DateTime.UtcNow.AddDays(-1));
            invoiceId = invoice.Id;
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync();
        }

        var scanner = CreateScanner(scopeFactory);
        await ScanAsync(scanner);

        using var verifyScope = scopeFactory.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var reloaded = await verifyDb.Invoices.SingleAsync(i => i.Id == invoiceId);
        reloaded.Status.Should().Be(InvoiceStatus.Overdue);

        var outbox = await verifyDb.OutboxMessages.ToListAsync();
        outbox.Should().ContainSingle();
        outbox[0].Type.Should().Be("InvoiceOverdue");
        outbox[0].ProcessedAt.Should().BeNull();
        outbox[0].Payload.Should().Contain(invoiceId.ToString());
    }

    private static async Task<Guid> SeedUnpaidInvoiceAsync(
        IServiceScopeFactory scopeFactory,
        DateTime dueDate,
        DateTime? archivedAt = null)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var (business, client) = SeedBusinessAndClient(db);
        var invoice = MakeInvoice(business.Id, client.Id, InvoiceStatus.Unpaid, dueDate);
        invoice.ArchivedAt = archivedAt;
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();
        return invoice.Id;
    }

    private static async Task AssertScanResultAsync(
        IServiceScopeFactory scopeFactory,
        Guid invoiceId,
        InvoiceStatus expectedStatus,
        int expectedOutboxCount)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var reloaded = await db.Invoices.SingleAsync(i => i.Id == invoiceId);
        reloaded.Status.Should().Be(expectedStatus);
        (await db.OutboxMessages.CountAsync()).Should().Be(expectedOutboxCount);
    }

    [Theory]
    [InlineData("2026-03-14T00:00:00Z")]
    [InlineData("2026-03-14T23:59:59Z")]
    public async Task UnpaidInvoiceDueBeforeStartOfTodayUtc_FlipsToOverdue(string dueDate)
    {
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory();
        var invoiceId = await SeedUnpaidInvoiceAsync(scopeFactory, Utc(dueDate));

        await ScanAsync(CreateScanner(scopeFactory, new SettableTimeProvider()));

        await AssertScanResultAsync(scopeFactory, invoiceId, InvoiceStatus.Overdue, expectedOutboxCount: 1);
    }

    [Theory]
    [InlineData("2026-03-15T00:00:00Z")] // how a date-only due date of "today" is stored
    [InlineData("2026-03-15T09:00:00Z")] // today, earlier than the current instant
    [InlineData("2026-03-15T23:59:59Z")] // today, later than the current instant
    [InlineData("2026-03-16T00:00:00Z")]
    public async Task UnpaidInvoiceDueTodayOrLater_IsNotFlipped_AndNoOutboxEntryWritten(string dueDate)
    {
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory();
        var invoiceId = await SeedUnpaidInvoiceAsync(scopeFactory, Utc(dueDate));

        await ScanAsync(CreateScanner(scopeFactory, new SettableTimeProvider()));

        await AssertScanResultAsync(scopeFactory, invoiceId, InvoiceStatus.Unpaid, expectedOutboxCount: 0);
    }

    [Fact]
    public async Task UnpaidInvoiceDueToday_FlipsOnlyOnceTheUtcDateIsTheFollowingDay()
    {
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory();
        var invoiceId = await SeedUnpaidInvoiceAsync(scopeFactory, Utc("2026-03-15T00:00:00Z"));
        var clock = new SettableTimeProvider();
        var scanner = CreateScanner(scopeFactory, clock);

        // Last second of the due date.
        clock.UtcNow = new DateTimeOffset(2026, 3, 15, 23, 59, 59, TimeSpan.Zero);
        await ScanAsync(scanner);
        await AssertScanResultAsync(scopeFactory, invoiceId, InvoiceStatus.Unpaid, expectedOutboxCount: 0);

        // 00:00 UTC the following day.
        clock.UtcNow = new DateTimeOffset(2026, 3, 16, 0, 0, 0, TimeSpan.Zero);
        await ScanAsync(scanner);
        await AssertScanResultAsync(scopeFactory, invoiceId, InvoiceStatus.Overdue, expectedOutboxCount: 1);
    }

    private static async Task<(IServiceScopeFactory ScopeFactory, TestDbProbe Probe)> SeedManyAsync(int count)
    {
        var probe = new TestDbProbe();
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory(services => services.AddSingleton(probe));

        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var (business, client) = SeedBusinessAndClient(db);
        db.Invoices.AddRange(Enumerable.Range(0, count).Select(_ =>
            MakeInvoice(business.Id, client.Id, InvoiceStatus.Unpaid, Utc("2026-03-01T00:00:00Z"))));
        await db.SaveChangesAsync();

        return (scopeFactory, probe);
    }

    private static async Task<(int Overdue, int Outbox)> CountAsync(IServiceScopeFactory scopeFactory)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return (await db.Invoices.CountAsync(i => i.Status == InvoiceStatus.Overdue),
            await db.OutboxMessages.CountAsync());
    }

    [Fact]
    public async Task ClaimsBatchesOfOneHundred_UntilNoneIsLeft_CommittingEachBatch()
    {
        var (scopeFactory, probe) = await SeedManyAsync(250);

        await ScanAsync(CreateScanner(scopeFactory, new SettableTimeProvider()));

        probe.ClaimBatchSizes.Should().Equal(100, 100, 100, 100);
        // Three batches, plus the empty claim that ends the pass.
        probe.Commits.Should().Be(4);
        (await CountAsync(scopeFactory)).Should().Be((250, 250));
    }

    [Fact]
    public async Task AConflictingBatchIsRetried_AndEarlierBatchesStayCommitted()
    {
        var (scopeFactory, probe) = await SeedManyAsync(150);
        var saves = 0;
        // The second batch's first save conflicts.
        probe.BeforeSave = () =>
        {
            if (++saves == 2)
            {
                throw new DbUpdateConcurrencyException("injected");
            }
        };

        await ScanAsync(CreateScanner(scopeFactory, new SettableTimeProvider()));

        saves.Should().Be(3);
        (await CountAsync(scopeFactory)).Should().Be((150, 150));
    }

    [Fact]
    public async Task ABatchThatAlwaysConflicts_EndsThePassAtTheRetryLimit()
    {
        var (scopeFactory, probe) = await SeedManyAsync(150);
        var saves = 0;
        probe.BeforeSave = () =>
        {
            if (++saves > 1)
            {
                throw new DbUpdateConcurrencyException("injected");
            }
        };

        await ScanAsync(CreateScanner(scopeFactory, new SettableTimeProvider()));

        // The first batch, then the second batch's attempt and three retries.
        saves.Should().Be(5);
        (await CountAsync(scopeFactory)).Should().Be((100, 100));
    }

    [Fact]
    public async Task ArchivedUnpaidInvoice_PastDueDate_IsNotFlipped()
    {
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory();
        var invoiceId = await SeedUnpaidInvoiceAsync(
            scopeFactory, Utc("2026-03-14T00:00:00Z"), archivedAt: Utc("2026-03-14T12:00:00Z"));

        await ScanAsync(CreateScanner(scopeFactory, new SettableTimeProvider()));

        await AssertScanResultAsync(scopeFactory, invoiceId, InvoiceStatus.Unpaid, expectedOutboxCount: 0);
    }

    [Fact]
    public async Task PartiallyPaidInvoicePastDue_FlipsToOverdue_AndWritesOutboxEntry()
    {
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory();
        Guid invoiceId;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var (business, client) = SeedBusinessAndClient(db);
            var invoice = MakeInvoice(business.Id, client.Id, InvoiceStatus.PartiallyPaid, DateTime.UtcNow.AddDays(-3));
            invoice.AmountPaid = 100m;
            invoiceId = invoice.Id;
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync();
        }

        await ScanAsync(CreateScanner(scopeFactory));

        await AssertScanResultAsync(scopeFactory, invoiceId, InvoiceStatus.Overdue, expectedOutboxCount: 1);
    }

    [Theory]
    [InlineData(InvoiceStatus.Paid)]
    [InlineData(InvoiceStatus.Cancelled)]
    [InlineData(InvoiceStatus.Overdue)]
    public async Task InvoiceInNonUnpaidStatus_PastDueDate_IsNeverReprocessed(InvoiceStatus status)
    {
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory();

        Guid invoiceId;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var (business, client) = SeedBusinessAndClient(db);
            var invoice = MakeInvoice(business.Id, client.Id, status, DateTime.UtcNow.AddDays(-30));
            invoiceId = invoice.Id;
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync();
        }

        var scanner = CreateScanner(scopeFactory);
        await ScanAsync(scanner);

        using var verifyScope = scopeFactory.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var reloaded = await verifyDb.Invoices.SingleAsync(i => i.Id == invoiceId);
        reloaded.Status.Should().Be(status);

        (await verifyDb.OutboxMessages.CountAsync()).Should().Be(0);
    }

    [Fact]
    public async Task RunningScanTwice_DoesNotReFlipOrDuplicateOutboxEntryForAnAlreadyOverdueInvoice()
    {
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory();

        Guid invoiceId;
        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var (business, client) = SeedBusinessAndClient(db);
            var invoice = MakeInvoice(business.Id, client.Id, InvoiceStatus.Unpaid, DateTime.UtcNow.AddDays(-1));
            invoiceId = invoice.Id;
            db.Invoices.Add(invoice);
            await db.SaveChangesAsync();
        }

        var scanner = CreateScanner(scopeFactory);

        // First pass: flips Unpaid -> Overdue, writes one outbox row.
        await ScanAsync(scanner);
        // Second pass: the invoice is now Overdue (no longer matches the scanner's
        // Status == Unpaid filter), so it must not be touched/queued again.
        await ScanAsync(scanner);

        using var verifyScope = scopeFactory.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var reloaded = await verifyDb.Invoices.SingleAsync(i => i.Id == invoiceId);
        reloaded.Status.Should().Be(InvoiceStatus.Overdue);

        (await verifyDb.OutboxMessages.CountAsync()).Should().Be(1);
    }
}
