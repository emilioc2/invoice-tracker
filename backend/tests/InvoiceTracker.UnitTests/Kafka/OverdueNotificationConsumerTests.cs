using System.Text.Json;
using Confluent.Kafka;
using FluentAssertions;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Application.Common.Models;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Domain.Events;
using InvoiceTracker.Infrastructure.Messaging;
using InvoiceTracker.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Npgsql;
using NSubstitute;

namespace InvoiceTracker.UnitTests.Kafka;

/// <summary>
/// Unit tests for <see cref="OverdueNotificationConsumer"/>, which only ingests: it records an
/// <c>OverdueReminder</c> row for <c>OverdueReminderDispatcher</c> to deliver and never generates a
/// PDF or sends email (both substitutes are registered to prove that).
///
/// Exercised against EF Core's in-memory provider via the private <c>HandleMessageAsync</c>, with a
/// substitute <see cref="IConsumer{TKey,TValue}"/> so that commit and seek can be asserted without a
/// Kafka broker.
/// </summary>
public class OverdueNotificationConsumerTests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly IEmailSender _emailSender = Substitute.For<IEmailSender>();
    private readonly IInvoicePdfService _pdfService = Substitute.For<IInvoicePdfService>();
    private readonly IConsumer<string, string> _kafka = Substitute.For<IConsumer<string, string>>();
    private readonly FailingSaveInterceptor _saves = new();
    private readonly IServiceScopeFactory _scopeFactory;

    public OverdueNotificationConsumerTests()
    {
        var databaseName = Guid.NewGuid().ToString();
        _scopeFactory = ScopeFactoryHelper.BuildScopeFactory(services =>
        {
            services.AddDbContext<TestApplicationDbContext>(options =>
                options.UseInMemoryDatabase(databaseName).AddInterceptors(_saves));
            services.AddSingleton(_emailSender);
            services.AddSingleton(_pdfService);
        });
    }

    /// <summary>Throws from the next save once armed, then behaves normally.</summary>
    private sealed class FailingSaveInterceptor : SaveChangesInterceptor
    {
        public Exception? NextFailure { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (NextFailure is { } failure)
            {
                NextFailure = null;
                throw failure;
            }

            return new ValueTask<InterceptionResult<int>>(result);
        }
    }

    private static InvoiceOverdueEvent MakeEvent() => new(
        Guid.NewGuid(),
        "InvoiceOverdue",
        DateTime.UtcNow,
        Guid.NewGuid(),
        Guid.NewGuid(),
        "INV-0001",
        Guid.NewGuid(),
        "Acme Co",
        "billing@acme.example",
        DateTime.UtcNow.AddDays(-1),
        1500.00m);

    private static ConsumeResult<string, string> Message(string payload, long offset = 7) => new()
    {
        Topic = "invoice-overdue",
        Partition = new Partition(0),
        Offset = new Offset(offset),
        Message = new Message<string, string> { Key = "key", Value = payload }
    };

    private static ConsumeResult<string, string> Message(InvoiceOverdueEvent @event) =>
        Message(JsonSerializer.Serialize(@event, JsonOptions));

    private Task HandleAsync(ConsumeResult<string, string> message)
    {
        var consumer = new OverdueNotificationConsumer(
            _scopeFactory, Options.Create(new KafkaSettings()), new OverdueTopicReadiness(), NullLogger<OverdueNotificationConsumer>.Instance);
        return PrivateMethodInvoker.InvokeAsync(consumer, "HandleMessageAsync", _kafka, message, CancellationToken.None);
    }

    private async Task SeedInvoiceAsync(
        InvoiceOverdueEvent @event,
        InvoiceStatus status,
        Guid? invoiceId = null,
        Guid? businessId = null,
        string? paymentDetails = null,
        DateTime? archivedAt = null)
    {
        var invoice = InvoiceSeeding.MakeInvoice(businessId ?? @event.BusinessId, @event.ClientId, status);
        invoice.Id = invoiceId ?? @event.InvoiceId;
        invoice.PaymentDetails = paymentDetails;
        invoice.ArchivedAt = archivedAt;

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
        db.Invoices.Add(invoice);
        await db.SaveChangesAsync();
    }

    private async Task SeedNotificationAsync(InvoiceOverdueEvent @event, NotificationStatus status)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
        db.Notifications.Add(new Notification
        {
            Id = Guid.NewGuid(),
            InvoiceId = @event.InvoiceId,
            NotificationType = NotificationType.OverdueReminder,
            Status = status,
            Channel = "Email",
            Message = "original message",
            SourceEventId = @event.EventId
        });
        await db.SaveChangesAsync();
    }

    private async Task<List<Notification>> NotificationsAsync()
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
        return await db.Notifications.AsNoTracking().ToListAsync();
    }

    private void AssertNothingWasSent()
    {
        _emailSender.ReceivedCalls().Should().BeEmpty();
        _pdfService.ReceivedCalls().Should().BeEmpty();
    }

    private void AssertCommitted(ConsumeResult<string, string> message)
    {
        _kafka.Received(1).Commit(message);
        _kafka.DidNotReceive().Seek(Arg.Any<TopicPartitionOffset>());
    }

    [Fact]
    public async Task NewEventForOwedInvoice_RecordsDuePendingReminder_AndCommits()
    {
        var @event = MakeEvent();
        await SeedInvoiceAsync(@event, InvoiceStatus.Overdue, paymentDetails: "Bank: 123-456");
        var message = Message(@event);
        var before = DateTime.UtcNow;

        await HandleAsync(message);

        var row = (await NotificationsAsync()).Should().ContainSingle().Subject;
        row.NotificationType.Should().Be(NotificationType.OverdueReminder);
        row.Status.Should().Be(NotificationStatus.Pending);
        row.InvoiceId.Should().Be(@event.InvoiceId);
        row.SourceEventId.Should().Be(@event.EventId);
        row.Channel.Should().Be("Email");
        row.AttemptCount.Should().Be(0);
        row.NextAttemptAt.Should().BeOnOrAfter(before).And.BeOnOrBefore(DateTime.UtcNow);
        row.LockedUntil.Should().BeNull();
        row.SentAt.Should().BeNull();
        row.Message.Should()
            .Contain($"Dear {@event.ClientName},")
            .And.Contain($"This is a reminder that invoice {@event.InvoiceNumber} is now overdue.")
            .And.Contain($"Amount due: {CurrencyFormatter.Format(@event.TotalAmount)}")
            .And.Contain($"Due date: {@event.DueDate:yyyy-MM-dd}")
            .And.Contain("Payment details: Bank: 123-456")
            .And.Contain("Please arrange payment as soon as possible. A copy of the invoice is attached for your reference.")
            .And.Contain("Thank you.");
        AssertCommitted(message);
        AssertNothingWasSent();
    }

    [Theory]
    [InlineData(NotificationStatus.Pending)]
    [InlineData(NotificationStatus.Sent)]
    [InlineData(NotificationStatus.Failed)]
    public async Task ExistingRow_InAnyStatus_IsLeftUnchanged_AndCommitted(NotificationStatus status)
    {
        var @event = MakeEvent();
        // Not owed any more: an existing row is still not touched at ingest.
        await SeedInvoiceAsync(@event, InvoiceStatus.Paid);
        await SeedNotificationAsync(@event, status);
        var message = Message(@event);

        await HandleAsync(message);

        var row = (await NotificationsAsync()).Should().ContainSingle().Subject;
        row.Status.Should().Be(status);
        row.Message.Should().Be("original message");
        row.NextAttemptAt.Should().BeNull();
        AssertCommitted(message);
        AssertNothingWasSent();
    }

    [Theory]
    [InlineData(InvoiceStatus.Draft, false)]
    [InlineData(InvoiceStatus.Unpaid, false)]
    [InlineData(InvoiceStatus.Paid, false)]
    [InlineData(InvoiceStatus.Cancelled, false)]
    [InlineData(InvoiceStatus.Overdue, true)]
    public async Task InvoiceNoLongerOwed_RecordsNothing_AndCommits(InvoiceStatus status, bool archived)
    {
        var @event = MakeEvent();
        await SeedInvoiceAsync(@event, status, archivedAt: archived ? DateTime.UtcNow : null);
        var message = Message(@event);

        await HandleAsync(message);

        (await NotificationsAsync()).Should().BeEmpty();
        AssertCommitted(message);
        AssertNothingWasSent();
    }

    [Fact]
    public async Task InvoiceNotFound_RecordsFailedRowThatIsNeverRetried_AndCommits()
    {
        var message = Message(MakeEvent());

        await HandleAsync(message);

        var row = (await NotificationsAsync()).Should().ContainSingle().Subject;
        row.Status.Should().Be(NotificationStatus.Failed);
        row.NextAttemptAt.Should().BeNull();
        AssertCommitted(message);
        AssertNothingWasSent();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task InvoiceLookup_IsScopedByBothInvoiceIdAndBusinessId(bool otherBusiness)
    {
        // An invoice matching only one of the two ids must not count as found.
        var @event = MakeEvent();
        await SeedInvoiceAsync(
            @event,
            InvoiceStatus.Cancelled,
            invoiceId: otherBusiness ? null : Guid.NewGuid(),
            businessId: otherBusiness ? Guid.NewGuid() : null,
            paymentDetails: "Someone else's bank details");

        await HandleAsync(Message(@event));

        var row = (await NotificationsAsync()).Should().ContainSingle().Subject;
        row.Status.Should().Be(NotificationStatus.Failed);
        row.Message.Should().NotContain("Someone else's bank details");
    }

    [Theory]
    [InlineData("null")]
    [InlineData("not json")]
    [InlineData("{\"eventId\":\"nope\"}")]
    public async Task UnparseablePayload_IsCommitted_AndRecordsNothing(string payload)
    {
        var message = Message(payload);

        await HandleAsync(message);

        (await NotificationsAsync()).Should().BeEmpty();
        AssertCommitted(message);
        AssertNothingWasSent();
    }

    [Fact]
    public async Task UniqueViolationOnSourceEventId_IsTreatedAsAlreadyRecorded_AndCommitted()
    {
        var @event = MakeEvent();
        await SeedInvoiceAsync(@event, InvoiceStatus.Overdue);
        _saves.NextFailure = new DbUpdateException("duplicate", new PostgresException(
            "duplicate key", "ERROR", "ERROR", PostgresErrorCodes.UniqueViolation,
            constraintName: "IX_Notifications_SourceEventId"));
        var message = Message(@event);

        await HandleAsync(message);

        AssertCommitted(message);
    }

    [Fact]
    public async Task IngestFailure_DoesNotCommit_SeeksBack_AndTheSameMessageSucceedsOnRetry()
    {
        var @event = MakeEvent();
        await SeedInvoiceAsync(@event, InvoiceStatus.Overdue);
        _saves.NextFailure = new DbUpdateException("database unavailable");
        var message = Message(@event);
        var started = System.Diagnostics.Stopwatch.StartNew();

        await HandleAsync(message);

        _kafka.DidNotReceive().Commit(Arg.Any<ConsumeResult<string, string>>());
        _kafka.Received(1).Seek(message.TopicPartitionOffset);
        started.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(4.9));
        (await NotificationsAsync()).Should().BeEmpty();

        await HandleAsync(message);

        _kafka.Received(1).Commit(message);
        (await NotificationsAsync()).Should().ContainSingle().Which.Status.Should().Be(NotificationStatus.Pending);
    }
}
