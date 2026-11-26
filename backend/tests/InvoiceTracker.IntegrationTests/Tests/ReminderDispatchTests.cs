using System.Collections.Concurrent;
using System.Reflection;
using System.Text.Json;
using FluentAssertions;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Application.Common.Models;
using InvoiceTracker.Application.Common.Services;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Domain.Events;
using InvoiceTracker.Infrastructure.Messaging;
using InvoiceTracker.Infrastructure.Pdf;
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
/// The reminder claim, outcome and expiry statements against real Postgres, and dispatcher passes
/// over them. Nothing is hosted in this suite, so claims and passes are invoked directly. Times are
/// fixed in 2001; each test first removes any reminder still carrying a NextAttemptAt, because
/// claiming is global across businesses.
/// </summary>
[Collection(IntegrationTestCollection.Name)]
public class ReminderDispatchTests : IntegrationTestBase, IAsyncLifetime
{
    private const int MaxAttempts = 5;

    private static readonly DateTime Now = new(2001, 6, 1, 12, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime LeaseUntil = Now.AddMinutes(5);

    public ReminderDispatchTests(IntegrationTestWebApplicationFactory factory) : base(factory)
    {
    }

    public async Task InitializeAsync()
    {
        await using var db = NewContext();
        await db.Notifications.Where(n => n.NextAttemptAt != null).ExecuteDeleteAsync();
    }

    public Task DisposeAsync() => Task.CompletedTask;

    private string ConnectionString =>
        Factory.Services.GetRequiredService<IConfiguration>().GetConnectionString("DefaultConnection")!;

    private ApplicationDbContext NewContext(string? connectionString = null) => new(
        new DbContextOptionsBuilder<ApplicationDbContext>().UseNpgsql(connectionString ?? ConnectionString).Options);

    private static Notification Row(
        Guid? invoiceId = null,
        NotificationStatus status = NotificationStatus.Pending,
        NotificationType type = NotificationType.OverdueReminder,
        DateTime? nextAttemptAt = null,
        bool noNextAttempt = false,
        DateTime? lockedUntil = null,
        int attemptCount = 0) => new()
    {
        Id = Guid.NewGuid(),
        InvoiceId = invoiceId ?? Guid.NewGuid(),
        Status = status,
        NotificationType = type,
        Channel = "Email",
        Message = "stored body",
        SourceEventId = Guid.NewGuid(),
        AttemptCount = attemptCount,
        NextAttemptAt = noNextAttempt ? null : nextAttemptAt ?? Now,
        LockedUntil = lockedUntil
    };

    private async Task AddAsync(params Notification[] rows)
    {
        await using var db = NewContext();
        db.Notifications.AddRange(rows);
        await db.SaveChangesAsync();
    }

    private async Task<Notification> ReloadAsync(Guid id)
    {
        await using var db = NewContext();
        return await db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id);
    }

    private async Task<Notification?> ClaimAsync()
    {
        await using var db = NewContext();
        return await db.ClaimNextDueReminderAsync(Now, LeaseUntil, MaxAttempts);
    }

    private async Task<(Guid BusinessId, Guid InvoiceId)> SeedOwedInvoiceAsync()
    {
        var (_, auth) = await RegisterBusinessAsync("reminders");
        var (_, invoiceId, _) = await SeedOverdueInvoiceWithNotificationAsync(auth.BusinessId!.Value);
        return (auth.BusinessId!.Value, invoiceId);
    }

    private sealed class RecordingSender : IEmailSender
    {
        public ConcurrentQueue<(string To, string? Key, byte[] Pdf)> Calls { get; } = new();

        public Func<Task>? OnSend { get; set; }

        public async Task SendAsync(
            string to,
            string subject,
            string body,
            IReadOnlyList<EmailAttachment> attachments,
            CancellationToken cancellationToken = default,
            string? idempotencyKey = null)
        {
            Calls.Enqueue((to, idempotencyKey, attachments.Single().Content));
            if (OnSend is not null)
            {
                await OnSend();
            }
        }
    }

    private sealed class SettableTimeProvider : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; }

        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    /// <summary>The production DbContext and PDF service over the test database.</summary>
    private ServiceProvider BuildServices(IEmailSender sender, params IInterceptor[] interceptors)
    {
        var services = new ServiceCollection();
        services.AddDbContext<ApplicationDbContext>(o => o.UseNpgsql(ConnectionString).AddInterceptors(interceptors));
        services.AddScoped<IApplicationDbContext>(p => p.GetRequiredService<ApplicationDbContext>());
        services.AddScoped<IPdfGenerator, QuestPdfInvoiceGenerator>();
        services.AddScoped<IInvoicePdfService, InvoicePdfService>();
        services.AddSingleton(sender);
        return services.BuildServiceProvider();
    }

    private static Task InvokePrivateAsync(object target, string method, params object[] args) =>
        (Task)target.GetType()
            .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Instance)!
            .Invoke(target, args)!;

    private static Task DispatchAsync(IServiceProvider services, TimeProvider clock) => InvokePrivateAsync(
        new OverdueReminderDispatcher(
            services.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<OverdueReminderDispatcher>.Instance,
            clock),
        "DispatchAsync",
        CancellationToken.None);

    [Fact]
    public async Task ConcurrentClaimsFromSeparateContexts_NeverReturnTheSameRow()
    {
        var rows = Enumerable.Range(0, 40).Select(_ => Row()).ToArray();
        await AddAsync(rows);
        var claimed = new ConcurrentBag<Guid>();

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            while (await ClaimAsync() is { } claim)
            {
                claimed.Add(claim.Id);
            }
        })));

        claimed.Should().OnlyHaveUniqueItems().And.BeEquivalentTo(rows.Select(r => r.Id));
        await using var db = NewContext();
        var ids = rows.Select(r => r.Id).ToList();
        (await db.Notifications.Where(n => ids.Contains(n.Id)).Select(n => n.AttemptCount).ToListAsync())
            .Should().OnlyContain(count => count == 1);
    }

    [Fact]
    public async Task RowLockedByAnOpenClaim_IsSkipped_NotWaitedOn()
    {
        var first = Row(nextAttemptAt: Now.AddMinutes(-2));
        var second = Row(nextAttemptAt: Now.AddMinutes(-1));
        await AddAsync(first, second);

        await using var holder = NewContext();
        await using var transaction = await holder.Database.BeginTransactionAsync();
        (await holder.ClaimNextDueReminderAsync(Now, LeaseUntil, MaxAttempts))!.Id.Should().Be(first.Id);

        // The uncommitted claim is still visible as unclaimed to others, but its row is locked.
        (await ClaimAsync().WaitAsync(TimeSpan.FromSeconds(10)))!.Id.Should().Be(second.Id);
        (await ClaimAsync().WaitAsync(TimeSpan.FromSeconds(10))).Should().BeNull();

        await transaction.CommitAsync();
    }

    [Fact]
    public async Task OnlyEligibleRowsAreClaimed_AndClaimingLeasesAndCounts()
    {
        var ineligible = new[]
        {
            Row(status: NotificationStatus.Sent),
            Row(type: NotificationType.InvoiceSent),
            Row(noNextAttempt: true),
            Row(nextAttemptAt: Now.AddSeconds(1)),
            Row(lockedUntil: Now.AddSeconds(1)),
            Row(attemptCount: MaxAttempts)
        };
        // A Failed row whose old lease has expired.
        var eligible = Row(status: NotificationStatus.Failed, lockedUntil: Now.AddSeconds(-1), attemptCount: 4);
        await AddAsync(ineligible);
        (await ClaimAsync()).Should().BeNull();
        await AddAsync(eligible);

        var claim = await ClaimAsync();

        claim!.Id.Should().Be(eligible.Id);
        claim.Message.Should().Be("stored body");
        claim.SourceEventId.Should().Be(eligible.SourceEventId);
        var saved = await ReloadAsync(eligible.Id);
        saved.Status.Should().Be(NotificationStatus.Pending);
        saved.AttemptCount.Should().Be(5);
        saved.LockedUntil.Should().Be(LeaseUntil);
        saved.NextAttemptAt.Should().Be(Now);
        (await ClaimAsync()).Should().BeNull();
    }

    [Fact]
    public async Task OutcomeIsWrittenOnlyIfNotSentAndAttemptCountStillMatches()
    {
        var current = Row(attemptCount: 2, lockedUntil: LeaseUntil);
        var sent = Row(status: NotificationStatus.Sent, attemptCount: 2);
        await AddAsync(current, sent);
        await using var db = NewContext();

        (await db.TryRecordReminderOutcomeAsync(current.Id, 1, NotificationStatus.Failed, null, null)).Should().BeFalse();
        (await db.TryRecordReminderOutcomeAsync(sent.Id, 2, NotificationStatus.Failed, null, Now)).Should().BeFalse();
        (await ReloadAsync(current.Id)).LockedUntil.Should().Be(LeaseUntil);
        (await ReloadAsync(sent.Id)).Status.Should().Be(NotificationStatus.Sent);

        (await db.TryRecordReminderOutcomeAsync(current.Id, 2, NotificationStatus.Sent, Now, null)).Should().BeTrue();
        var saved = await ReloadAsync(current.Id);
        saved.Status.Should().Be(NotificationStatus.Sent);
        saved.SentAt.Should().Be(Now);
        saved.NextAttemptAt.Should().BeNull();
        saved.LockedUntil.Should().BeNull();
    }

    [Fact]
    public async Task OnlyAbandonedFinalAttemptsAreFailed()
    {
        var abandoned = Row(attemptCount: 5, lockedUntil: Now.AddSeconds(-1));
        var stillRunning = Row(attemptCount: 5, lockedUntil: Now.AddSeconds(1));
        var retryable = Row(attemptCount: 4, lockedUntil: Now.AddSeconds(-1));
        var manual = Row(type: NotificationType.InvoiceSent, attemptCount: 5, lockedUntil: Now.AddSeconds(-1));
        await AddAsync(abandoned, stillRunning, retryable, manual);

        await using var db = NewContext();
        (await db.FailExpiredFinalReminderAttemptsAsync(Now, MaxAttempts)).Should().Be(1);

        var saved = await ReloadAsync(abandoned.Id);
        saved.Status.Should().Be(NotificationStatus.Failed);
        saved.NextAttemptAt.Should().BeNull();
        saved.LockedUntil.Should().BeNull();
        foreach (var untouched in new[] { stillRunning, retryable, manual })
        {
            (await ReloadAsync(untouched.Id)).Status.Should().Be(NotificationStatus.Pending);
        }
    }

    [Fact]
    public async Task ClaimIsCommittedBeforeSend_AndAFailedReminderIsRetriedOnceDue()
    {
        var (_, invoiceId) = await SeedOwedInvoiceAsync();
        var row = Row(invoiceId);
        await AddAsync(row);

        Notification? seenDuringSend = null;
        var attempt = 0;
        var sender = new RecordingSender();
        sender.OnSend = async () =>
        {
            // A separate connection, so only committed state is visible.
            seenDuringSend = await ReloadAsync(row.Id);
            if (++attempt == 1)
            {
                throw new InvalidOperationException("provider down");
            }
        };
        await using var services = BuildServices(sender);
        var clock = new SettableTimeProvider { UtcNow = new DateTimeOffset(Now) };

        await DispatchAsync(services, clock);

        seenDuringSend!.Status.Should().Be(NotificationStatus.Pending);
        seenDuringSend.AttemptCount.Should().Be(1);
        seenDuringSend.LockedUntil.Should().Be(LeaseUntil);
        var failed = await ReloadAsync(row.Id);
        failed.Status.Should().Be(NotificationStatus.Failed);
        failed.NextAttemptAt.Should().Be(Now.AddMinutes(1));

        clock.UtcNow = clock.UtcNow.AddMinutes(1);
        await DispatchAsync(services, clock);

        var sent = await ReloadAsync(row.Id);
        sent.Status.Should().Be(NotificationStatus.Sent);
        sent.AttemptCount.Should().Be(2);
        sent.NextAttemptAt.Should().BeNull();
        sent.LockedUntil.Should().BeNull();

        // Both attempts sent the same request: same key, same recipient, same PDF bytes.
        var calls = sender.Calls.ToArray();
        calls.Should().HaveCount(2);
        calls[1].Key.Should().Be(calls[0].Key).And.StartWith($"overdue-reminder/{row.SourceEventId}/");
        calls[1].To.Should().Be(calls[0].To);
        calls[1].Pdf.Should().Equal(calls[0].Pdf);
    }

    [Fact]
    public async Task TwoDispatchersRunningAtOnce_SendEachReminderOnce()
    {
        var (_, invoiceId) = await SeedOwedInvoiceAsync();
        var rows = Enumerable.Range(0, 10).Select(_ => Row(invoiceId)).ToArray();
        await AddAsync(rows);
        var sender = new RecordingSender();
        await using var services = BuildServices(sender);
        var clock = new SettableTimeProvider { UtcNow = new DateTimeOffset(Now) };

        await Task.WhenAll(
            Task.Run(() => DispatchAsync(services, clock)),
            Task.Run(() => DispatchAsync(services, clock)));

        sender.Calls.Select(c => c.Key).Should().HaveCount(10).And.OnlyHaveUniqueItems();
    }

    /// <summary>Lets a competing consumer record the same event between the lookup and the save.</summary>
    private sealed class CompetingInsert : SaveChangesInterceptor
    {
        public Func<Task>? Action { get; set; }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            await Action!();
            return result;
        }
    }

    [Fact]
    public async Task Ingest_StoresABodyOverTwoThousandCharacters_AndTreatsALostRaceAsRecorded()
    {
        var (businessId, invoiceId) = await SeedOwedInvoiceAsync();
        var @event = new InvoiceOverdueEvent(
            Guid.NewGuid(), "InvoiceOverdue", Now, invoiceId, businessId, "INV-0001", Guid.NewGuid(),
            new string('x', 3000), "billing@acme.example", Now, 100m);
        var payload = JsonSerializer.Serialize(@event, new JsonSerializerOptions(JsonSerializerDefaults.Web));

        var competing = new CompetingInsert { Action = () => Task.CompletedTask };
        await using var services = BuildServices(new RecordingSender(), competing);
        var consumer = new OverdueNotificationConsumer(
            services.GetRequiredService<IServiceScopeFactory>(),
            Options.Create(new KafkaSettings()),
            new OverdueTopicReadiness(),
            NullLogger<OverdueNotificationConsumer>.Instance);

        await InvokePrivateAsync(consumer, "IngestAsync", payload, CancellationToken.None);

        await using (var db = NewContext())
        {
            var stored = await db.Notifications.SingleAsync(n => n.SourceEventId == @event.EventId);
            stored.Message.Length.Should().BeGreaterThan(3000);
            stored.NextAttemptAt.Should().NotBeNull();
        }

        var raced = @event with { EventId = Guid.NewGuid() };
        competing.Action = () =>
        {
            var other = Row(invoiceId, noNextAttempt: true);
            other.SourceEventId = raced.EventId;
            return AddAsync(other);
        };

        // Returning rather than throwing is what lets the offset be committed.
        await InvokePrivateAsync(
            consumer, "IngestAsync",
            JsonSerializer.Serialize(raced, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
            CancellationToken.None);

        await using var verify = NewContext();
        (await verify.Notifications.CountAsync(n => n.SourceEventId == raced.EventId)).Should().Be(1);
    }

    [Fact]
    public async Task Migration_LeavesExistingRowsUnscheduled_SoTheyAreNeverClaimed()
    {
        var connectionString = new NpgsqlConnectionStringBuilder(ConnectionString)
        {
            Database = $"migration_{Guid.NewGuid():N}"
        }.ConnectionString;

        await using var db = NewContext(connectionString);
        try
        {
            var migrator = db.GetService<IMigrator>();
            await migrator.MigrateAsync("AddInvoiceConcurrencyToken");
            foreach (var status in new[] { "Pending", "Failed", "Sent" })
            {
                await db.Database.ExecuteSqlAsync(
                    $"""
                     INSERT INTO "Notifications" ("Id", "InvoiceId", "Status", "NotificationType", "Channel", "Message", "SourceEventId")
                     VALUES ({Guid.NewGuid()}, {Guid.NewGuid()}, {status}, 'OverdueReminder', 'Email', 'old', {Guid.NewGuid()})
                     """);
            }

            await migrator.MigrateAsync();

            var rows = await db.Notifications.AsNoTracking().ToListAsync();
            rows.Should().HaveCount(3).And.OnlyContain(
                n => n.AttemptCount == 0 && n.NextAttemptAt == null && n.LockedUntil == null && n.Message == "old");
            (await db.ClaimNextDueReminderAsync(DateTime.UtcNow, DateTime.UtcNow.AddMinutes(5), MaxAttempts))
                .Should().BeNull();
        }
        finally
        {
            await db.Database.EnsureDeletedAsync();
        }
    }
}
