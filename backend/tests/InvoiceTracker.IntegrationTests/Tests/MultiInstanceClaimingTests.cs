using System.Collections.Concurrent;
using System.Reflection;
using FluentAssertions;
using InvoiceTracker.Api.BackgroundServices;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Infrastructure.Messaging;
using InvoiceTracker.Infrastructure.Persistence;
using InvoiceTracker.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;

namespace InvoiceTracker.IntegrationTests.Tests;

/// <summary>
/// Two scanners and two relays over one real Postgres. Overlap is forced by holding the first one
/// open mid-batch rather than relying on timing.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class MultiInstanceClaimingTests : IntegrationTestBase, IAsyncLifetime
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    public MultiInstanceClaimingTests(IntegrationTestWebApplicationFactory factory) : base(factory)
    {
    }

    // Claiming is global, so start from an empty outbox.
    public async Task InitializeAsync()
    {
        await using var db = NewContext();
        await db.OutboxMessages.ExecuteDeleteAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private string ConnectionString =>
        Factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;

    private ApplicationDbContext NewContext() => new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(ConnectionString).Options);

    private ServiceProvider BuildServices(IEventPublisher? publisher = null, params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(o => o.UseNpgsql(ConnectionString).AddInterceptors(interceptors));
        services.AddScoped<IApplicationDbContext>(p => p.GetRequiredService<ApplicationDbContext>());
        services.AddSingleton(publisher ?? new NoOpEventPublisher());
        return services.BuildServiceProvider();
    }

    private static Task InvokePrivateAsync(object target, string method) =>
        (Task)target.GetType()
            .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(target, new object[] { CancellationToken.None })!;

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static Task ScanAsync(IServiceProvider services) => InvokePrivateAsync(
        new OverdueInvoiceScannerService(
            services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<OverdueInvoiceScannerService>.Instance,
            // Far in the past, so the cross-business scan cannot touch other tests' invoices.
            new FixedTimeProvider(new DateTimeOffset(1970, 6, 15, 12, 0, 0, TimeSpan.Zero))),
        "ScanAsync");

    private static Task RelayAsync(IServiceProvider services) => InvokePrivateAsync(
        new OutboxRelayService(
            services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            Options.Create(new KafkaSettings()),
            new OverdueTopicReadiness(),
            NullLogger<OutboxRelayService>.Instance),
        "RelayAsync");

    private sealed class PauseFirstSave : SaveChangesInterceptor
    {
        private int _saves;

        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _saves) == 1)
            {
                Reached.SetResult();
                await Release.Task.WaitAsync(Timeout, cancellationToken);
            }

            return result;
        }
    }

    private sealed class GatedPublisher : IEventPublisher
    {
        private int _calls;

        public ConcurrentQueue<string> Keys { get; } = new();
        public bool PauseFirst { get; set; }
        public TaskCompletionSource Reached { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task PublishAsync(string topic, string key, string payload, CancellationToken cancellationToken = default)
        {
            Keys.Enqueue(key);
            if (Interlocked.Increment(ref _calls) == 1 && PauseFirst)
            {
                Reached.SetResult();
                await Release.Task.WaitAsync(Timeout, cancellationToken);
            }
        }
    }

    private async Task<List<Guid>> SeedUnpaidAsync(int count)
    {
        var (_, auth) = await RegisterBusinessAsync("claiming");
        var businessId = auth.BusinessId!.Value;
        var now = DateTime.UtcNow;

        await using var db = NewContext();
        var client = new Client
        {
            Id = Guid.NewGuid(),
            BusinessId = businessId,
            Name = "Claiming Client",
            Email = UniqueEmail("claiming-client"),
            Phone = "555-0100",
            Address = "1 Claim Street",
            CreatedAtDate = now,
            LastModifiedDate = now
        };
        db.Clients.Add(client);

        var ids = new List<Guid>();
        for (var i = 0; i < count; i++)
        {
            var invoice = new Invoice
            {
                Id = Guid.NewGuid(),
                BusinessId = businessId,
                ClientId = client.Id,
                InvoiceNumber = $"INV-{i:D4}",
                CreatedAtDate = now,
                IssueDate = now,
                DueDate = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc),
                Total = 100m,
                Subtotal = 100m,
                LastModifiedDate = now
            };
            invoice.TransitionTo(InvoiceStatus.Unpaid);
            db.Invoices.Add(invoice);
            ids.Add(invoice.Id);
        }

        await db.SaveChangesAsync();
        return ids;
    }

    private async Task AssertFlaggedExactlyOnceAsync(IReadOnlyCollection<Guid> ids)
    {
        await using var db = NewContext();
        var idList = ids.ToList();
        (await db.Invoices.CountAsync(i => idList.Contains(i.Id) && i.Status == InvoiceStatus.Overdue))
            .Should().Be(ids.Count);
        var payloads = await db.OutboxMessages.Select(m => m.Payload).ToListAsync();
        payloads.SelectMany(p => ids.Where(id => p.Contains(id.ToString())))
            .Should().OnlyHaveUniqueItems().And.HaveCount(ids.Count);
    }

    [Fact]
    public async Task ASecondScanner_SkipsTheBatchTheFirstHolds_AndEachInvoiceIsFlaggedOnce()
    {
        var ids = await SeedUnpaidAsync(130);
        var pause = new PauseFirstSave();
        await using var first = BuildServices(interceptors: pause);
        await using var second = BuildServices();

        var firstPass = Task.Run(() => ScanAsync(first));
        await pause.Reached.Task.WaitAsync(Timeout);

        // Completes without waiting on the first scanner's locks, and takes only the other 30.
        await ScanAsync(second).WaitAsync(Timeout);
        await using (var db = NewContext())
        {
            var idList = ids.ToList();
            (await db.Invoices.CountAsync(i => idList.Contains(i.Id) && i.Status == InvoiceStatus.Overdue))
                .Should().Be(30);
        }

        pause.Release.SetResult();
        await firstPass.WaitAsync(Timeout);

        await AssertFlaggedExactlyOnceAsync(ids);
    }

    private static readonly DateTime ClaimCutoff = new(1970, 6, 15, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task ARowLockedElsewhere_IsSkipped_AndFlaggedByALaterPass()
    {
        var ids = await SeedUnpaidAsync(3);
        await using var services = BuildServices();

        await using (var holder = NewContext())
        {
            await using var transaction = await holder.Database.BeginTransactionAsync();
            await holder.Database.ExecuteSqlAsync($"""SELECT 1 FROM "Invoices" WHERE "Id" = {ids[0]} FOR UPDATE""");

            await ScanAsync(services).WaitAsync(Timeout);

            await using var db = NewContext();
            (await db.Invoices.SingleAsync(i => i.Id == ids[0])).Status.Should().Be(InvoiceStatus.Unpaid);
        }

        await ScanAsync(services);

        await AssertFlaggedExactlyOnceAsync(ids);
    }

    [Fact]
    public async Task InvoiceClaim_ReturnsOnlyEligibleUnlockedRows_WithTheirConcurrencyToken()
    {
        var ids = await SeedUnpaidAsync(5);
        await using (var db = NewContext())
        {
            await db.Invoices.Where(i => i.Id == ids[2])
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.DueDate, ClaimCutoff));
            await db.Invoices.Where(i => i.Id == ids[3])
                .ExecuteUpdateAsync(s => s.SetProperty(i => i.ArchivedAt, DateTime.UtcNow));
            var paid = await db.Invoices.SingleAsync(i => i.Id == ids[4]);
            paid.TransitionTo(InvoiceStatus.Paid);
            await db.SaveChangesAsync();
        }

        await using var first = NewContext();
        await using var firstTransaction = await first.Database.BeginTransactionAsync();
        var claimedFirst = await first.ClaimOverdueInvoicesAsync(ClaimCutoff, 1);

        await using var second = NewContext();
        await using var secondTransaction = await second.Database.BeginTransactionAsync();
        var claimedSecond = await second.ClaimOverdueInvoicesAsync(ClaimCutoff, 100).WaitAsync(Timeout);

        claimedFirst.Concat(claimedSecond).Select(i => i.Id).Should().BeEquivalentTo(new[] { ids[0], ids[1] });
        claimedFirst.Should().ContainSingle();
        var claimed = claimedSecond.Single();
        var xmin = await second.Database
            .SqlQuery<long>($"""SELECT xmin::text::bigint AS "Value" FROM "Invoices" WHERE "Id" = {claimed.Id}""")
            .ToListAsync();
        second.Entry(claimed).State.Should().Be(EntityState.Unchanged);
        second.Entry(claimed).Property<uint>("Version").CurrentValue.Should().Be((uint)xmin.Single()).And.NotBe(0u);

        // Not left Unpaid, where a later test's scan would pick them up.
        await firstTransaction.RollbackAsync();
        await secondTransaction.RollbackAsync();
        await using var cleanup = NewContext();
        await cleanup.Invoices.Where(i => ids.Contains(i.Id))
            .ExecuteUpdateAsync(s => s.SetProperty(i => i.ArchivedAt, DateTime.UtcNow));
    }

    private static OutboxMessage Message(
        DateTime occurredAt, DateTime? processedAt = null, DateTime? nextAttemptAt = null) => new()
    {
        Id = Guid.NewGuid(),
        Type = "InvoiceOverdue",
        Payload = $$"""{"invoiceId":"{{Guid.NewGuid()}}"}""",
        OccurredAt = occurredAt,
        ProcessedAt = processedAt,
        NextAttemptAt = nextAttemptAt
    };

    [Fact]
    public async Task OutboxClaim_ReturnsAtMostTwentyEligibleRows_OldestFirst_SkippingLockedOnes()
    {
        var now = new DateTime(2026, 3, 15, 12, 0, 0, DateTimeKind.Utc);
        var processed = Message(now.AddDays(-2), processedAt: now);
        var backingOff = Message(now.AddDays(-2), nextAttemptAt: now.AddSeconds(1));
        var retryDue = Message(now.AddDays(-1), nextAttemptAt: now);
        var rest = Enumerable.Range(0, 30).Select(i => Message(now.AddHours(-1).AddSeconds(i))).ToList();
        await using (var db = NewContext())
        {
            // Inserted newest first, so the order cannot come from the table.
            db.OutboxMessages.AddRange(rest.AsEnumerable().Reverse().Append(processed).Append(backingOff).Append(retryDue));
            await db.SaveChangesAsync();
        }

        var expected = rest.Prepend(retryDue).Select(m => m.Id).ToList();
        await using var first = NewContext();
        await using var firstTransaction = await first.Database.BeginTransactionAsync();
        (await first.ClaimOutboxMessagesAsync(now, 20)).Select(m => m.Id)
            .Should().BeEquivalentTo(expected.Take(20));

        await using var second = NewContext();
        await using var secondTransaction = await second.Database.BeginTransactionAsync();
        (await second.ClaimOutboxMessagesAsync(now, 20).WaitAsync(Timeout)).Select(m => m.Id)
            .Should().BeEquivalentTo(expected.Skip(20));
    }

    private sealed class FailingPublisher : IEventPublisher
    {
        public Task PublishAsync(string topic, string key, string payload, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("broker down");
    }

    [Fact]
    public async Task FailedPublishes_AreCommittedWithTheirBackoff()
    {
        var rows = Enumerable.Range(0, 5).Select(i => Message(DateTime.UtcNow.AddHours(-1).AddSeconds(i))).ToList();
        await using (var db = NewContext())
        {
            db.OutboxMessages.AddRange(rows);
            await db.SaveChangesAsync();
        }

        var before = DateTime.UtcNow;
        await using var services = BuildServices(new FailingPublisher());
        await RelayAsync(services);

        await using var verify = NewContext();
        var saved = await verify.OutboxMessages.OrderBy(m => m.OccurredAt).ToListAsync();
        saved.Should().OnlyContain(m => m.ProcessedAt == null);
        saved.Select(m => m.AttemptCount).Should().Equal(1, 1, 1, 0, 0);
        saved.Take(3).Should().OnlyContain(m => m.NextAttemptAt >= before.AddSeconds(14));
        saved.Skip(3).Should().OnlyContain(m => m.NextAttemptAt == null);
    }

    [Fact]
    public async Task Migration_LeavesExistingOutboxRowsEligibleImmediately()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            Database = $"migration_{Guid.NewGuid():N}"
        }.ConnectionString;

        await using var db = new ApplicationDbContext(
            new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString).Options);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("AddOverdueReminderRetry");
            await db.Database.ExecuteSqlAsync(
                $"""
                 INSERT INTO "OutboxMessages" ("Id", "Type", "Payload", "OccurredAt")
                 VALUES ({Guid.NewGuid()}, 'InvoiceOverdue', 'old', {DateTime.UtcNow})
                 """);

            await migrator.MigrateAsync();

            var row = await db.OutboxMessages.AsNoTracking().SingleAsync();
            row.AttemptCount.Should().Be(0);
            row.NextAttemptAt.Should().BeNull();
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }

    [Fact]
    public async Task Migration_CreatesThePartialIndexOnDueDate()
    {
        await using var db = NewContext();
        var definition = await db.Database
            .SqlQuery<string>($"""SELECT indexdef AS "Value" FROM pg_indexes WHERE indexname = 'IX_Invoices_DueDate'""")
            .ToListAsync();

        definition.Single().Should().Contain("(\"DueDate\")").And.Contain("WHERE")
            .And.Contain("Unpaid").And.Contain("PartiallyPaid").And.Contain("\"ArchivedAt\" IS NULL");
    }

    [Fact]
    public async Task TwoRelaysRunningTogether_PublishEachRowOnce()
    {
        var keys = Enumerable.Range(0, 50).Select(_ => Guid.NewGuid().ToString()).ToList();
        var start = DateTime.UtcNow.AddHours(-1);
        await using (var db = NewContext())
        {
            db.OutboxMessages.AddRange(keys.Select((key, i) => new OutboxMessage
            {
                Id = Guid.NewGuid(),
                Type = "InvoiceOverdue",
                Payload = $$"""{"invoiceId":"{{key}}"}""",
                OccurredAt = start.AddSeconds(i)
            }));
            await db.SaveChangesAsync();
        }

        var publisher = new GatedPublisher { PauseFirst = true };
        await using var services = BuildServices(publisher);

        var firstPass = Task.Run(() => RelayAsync(services));
        await publisher.Reached.Task.WaitAsync(Timeout);

        // The first relay holds the oldest 20; the second publishes the remaining 30 without waiting.
        await RelayAsync(services).WaitAsync(Timeout);
        publisher.Keys.Skip(1).Should().Equal(keys.Skip(20));

        publisher.Release.SetResult();
        await firstPass.WaitAsync(Timeout);

        publisher.Keys.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(keys);
        await using var verify = NewContext();
        (await verify.OutboxMessages.CountAsync(m => m.ProcessedAt == null)).Should().Be(0);
    }
}
