using FluentAssertions;
using InvoiceTracker.Application.Common.Exceptions;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Application.Common.Models;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Infrastructure.Messaging;
using InvoiceTracker.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace InvoiceTracker.UnitTests.Kafka;

/// <summary>
/// Unit tests for <see cref="OverdueReminderDispatcher"/>. Claiming and the outcome write are faked
/// by <see cref="TestApplicationDbContext"/>; the real SQL is covered by the integration tests.
/// </summary>
public class OverdueReminderDispatcherTests
{
    private const string StoredBody = "Dear Wayne Enterprises,\n\nstored at ingest";

    private static readonly DateTime Start = new(2026, 3, 10, 12, 0, 0, DateTimeKind.Utc);

    private readonly IEmailSender _emailSender = Substitute.For<IEmailSender>();
    private readonly IInvoicePdfService _pdfService = Substitute.For<IInvoicePdfService>();
    private readonly SettableTimeProvider _clock = new() { UtcNow = new DateTimeOffset(Start) };
    private readonly IServiceScopeFactory _scopeFactory;

    public OverdueReminderDispatcherTests()
    {
        _pdfService
            .GenerateAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(new InvoicePdfGenerationResult(new byte[] { 1, 2, 3 }, "INV-0042"));
        _scopeFactory = ScopeFactoryHelper.BuildScopeFactory(services =>
        {
            services.AddSingleton(_emailSender);
            services.AddSingleton(_pdfService);
        });
    }

    private Task DispatchAsync(CancellationToken cancellationToken = default)
    {
        var dispatcher = new OverdueReminderDispatcher(
            _scopeFactory,
            new ConfigurationBuilder().Build(),
            NullLogger<OverdueReminderDispatcher>.Instance,
            _clock);
        return PrivateMethodInvoker.InvokeAsync(dispatcher, "DispatchAsync", cancellationToken);
    }

    private async Task<(Invoice Invoice, Client Client, Notification Row)> SeedAsync(
        InvoiceStatus status = InvoiceStatus.Overdue,
        bool archived = false,
        int attemptCount = 0,
        NotificationStatus rowStatus = NotificationStatus.Pending,
        DateTime? lockedUntil = null)
    {
        var business = InvoiceSeeding.MakeBusiness();
        var client = InvoiceSeeding.MakeClient(business.Id);
        var invoice = InvoiceSeeding.MakeInvoice(business.Id, client.Id, status, "INV-0042");
        invoice.ArchivedAt = archived ? Start : null;
        var row = new Notification
        {
            Id = Guid.NewGuid(),
            InvoiceId = invoice.Id,
            NotificationType = NotificationType.OverdueReminder,
            Status = rowStatus,
            Channel = "Email",
            Message = StoredBody,
            SourceEventId = Guid.NewGuid(),
            AttemptCount = attemptCount,
            NextAttemptAt = Start,
            LockedUntil = lockedUntil
        };

        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
        db.AddRange(business, client, invoice, row);
        await db.SaveChangesAsync();
        return (invoice, client, row);
    }

    private async Task<Notification> ReloadAsync(Guid id)
    {
        using var scope = _scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
        return await db.Notifications.AsNoTracking().SingleAsync(n => n.Id == id);
    }

    private void SendThrows(Exception exception) => _emailSender
        .SendAsync(default!, default!, default!, default!, default, default)
        .ReturnsForAnyArgs(Task.FromException(exception));

    private int SendCount => _emailSender.ReceivedCalls().Count();

    private static string ExpectedBody(Invoice invoice, Client client) => InvoiceEmailContentBuilder.BuildOverdueReminder(
        invoice.InvoiceNumber, client.Name, invoice.Total, invoice.DueDate, invoice.PaymentDetails, invoice.AmountPaid).Body;

    [Fact]
    public async Task ClaimSupersededBeforeTheBodyIsStored_SendsNothing_AndWritesNothing()
    {
        var (_, _, row) = await SeedAsync();
        // Another instance claims the row again while this attempt is rendering the PDF.
        _pdfService
            .GenerateAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .Returns(async _ =>
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
                var current = await db.Notifications.SingleAsync(n => n.Id == row.Id);
                current.AttemptCount++;
                current.NextAttemptAt = Start.AddHours(1);
                await db.SaveChangesAsync();
                return new InvoicePdfGenerationResult(new byte[] { 1 }, "INV-0042");
            });

        await DispatchAsync();

        SendCount.Should().Be(0);
        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Pending);
        saved.Message.Should().Be(StoredBody);
        saved.NextAttemptAt.Should().Be(Start.AddHours(1));
    }

    [Fact]
    public async Task BalanceChangedBetweenAttempts_GivesANewKeyAndANewBody()
    {
        var (invoice, _, row) = await SeedAsync();
        var sends = new List<(string Body, string? Key)>();
        _emailSender
            .SendAsync(default!, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(call =>
            {
                sends.Add((call.ArgAt<string>(2), call.ArgAt<string?>(5)));
                return Task.FromException(new InvalidOperationException("down"));
            });

        await DispatchAsync();
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await DispatchAsync();

        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
            (await db.Invoices.SingleAsync(i => i.Id == invoice.Id)).AmountPaid = 400m;
            await db.SaveChangesAsync();
        }

        _clock.UtcNow = _clock.UtcNow.AddMinutes(5);
        await DispatchAsync();

        sends[1].Should().Be(sends[0]);
        sends[0].Body.Should().Contain($"Amount due: {CurrencyFormatter.Format(1000m)}");
        sends[2].Key.Should().NotBe(sends[0].Key).And.StartWith($"overdue-reminder/{row.SourceEventId}/");
        sends[2].Body.Should().Contain($"Balance due: {CurrencyFormatter.Format(600m)}")
            .And.Contain($"Amount paid: {CurrencyFormatter.Format(400m)}");
        (await ReloadAsync(row.Id)).Message.Should().Be(sends[2].Body);
    }

    [Fact]
    public async Task Success_SendsRebuiltBodyAndPdfToClientsCurrentEmail_StoresIt_ThenRecordsSent()
    {
        var (invoice, client, row) = await SeedAsync();

        IReadOnlyList<EmailAttachment>? attachments = null;
        string? key = null;
        _emailSender
            .When(x => x.SendAsync(
                Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(),
                Arg.Any<IReadOnlyList<EmailAttachment>>(), Arg.Any<CancellationToken>(), Arg.Any<string?>()))
            .Do(call =>
            {
                attachments = call.ArgAt<IReadOnlyList<EmailAttachment>>(3);
                key = call.ArgAt<string?>(5);
            });

        await DispatchAsync();

        await _pdfService.Received(1).GenerateAsync(invoice.Id, invoice.BusinessId, Arg.Any<CancellationToken>());
        await _emailSender.Received(1).SendAsync(
            client.Email, "Invoice INV-0042 is overdue", ExpectedBody(invoice, client),
            Arg.Any<IReadOnlyList<EmailAttachment>>(), Arg.Any<CancellationToken>(), Arg.Any<string?>());
        attachments.Should().ContainSingle();
        attachments![0].FileName.Should().Be("INV-0042.pdf");
        attachments[0].Content.Should().Equal(1, 2, 3);
        attachments[0].ContentType.Should().Be("application/pdf");
        key.Should().MatchRegex($"^overdue-reminder/{row.SourceEventId}/[0-9a-f]{{16}}$");

        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Sent);
        saved.Message.Should().Be(ExpectedBody(invoice, client));
        saved.SentAt.Should().Be(Start);
        saved.AttemptCount.Should().Be(1);
        saved.NextAttemptAt.Should().BeNull();
        saved.LockedUntil.Should().BeNull();
    }

    [Fact]
    public async Task IdempotencyKey_IsStableAcrossAttempts_AndChangesWithTheRecipient()
    {
        var (invoice, client, row) = await SeedAsync();
        var keys = new List<string?>();
        _emailSender
            .SendAsync(default!, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(call =>
            {
                keys.Add(call.ArgAt<string?>(5));
                return Task.FromException(new InvalidOperationException("down"));
            });

        await DispatchAsync();
        _clock.UtcNow = _clock.UtcNow.AddMinutes(1);
        await DispatchAsync();

        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
            (await db.Clients.SingleAsync(c => c.Id == client.Id)).Email = "corrected@wayne.example";
            await db.SaveChangesAsync();
        }

        _clock.UtcNow = _clock.UtcNow.AddMinutes(5);
        await DispatchAsync();

        keys.Should().HaveCount(3);
        keys[1].Should().Be(keys[0]);
        keys[2].Should().NotBe(keys[0]).And.StartWith($"overdue-reminder/{row.SourceEventId}/");
        await _emailSender.Received(1).SendAsync(
            "corrected@wayne.example", Arg.Any<string>(), ExpectedBody(invoice, client),
            Arg.Any<IReadOnlyList<EmailAttachment>>(), Arg.Any<CancellationToken>(), keys[2]);
    }

    [Fact]
    public async Task Failures_FollowTheRetrySchedule_AndStopAfterTheFifthAttempt()
    {
        var (_, _, row) = await SeedAsync();
        SendThrows(new InvalidOperationException("provider down"));
        var delays = new[] { 1, 5, 30, 120 }.Select(m => TimeSpan.FromMinutes(m)).ToArray();

        for (var attempt = 1; attempt <= 4; attempt++)
        {
            await DispatchAsync();

            var saved = await ReloadAsync(row.Id);
            saved.Status.Should().Be(NotificationStatus.Failed);
            saved.AttemptCount.Should().Be(attempt);
            saved.NextAttemptAt.Should().Be(_clock.UtcNow.UtcDateTime + delays[attempt - 1]);
            saved.LockedUntil.Should().BeNull();

            // Not due yet one second early.
            _clock.UtcNow += delays[attempt - 1] - TimeSpan.FromSeconds(1);
            await DispatchAsync();
            SendCount.Should().Be(attempt);
            _clock.UtcNow += TimeSpan.FromSeconds(1);
        }

        await DispatchAsync();

        var final = await ReloadAsync(row.Id);
        final.Status.Should().Be(NotificationStatus.Failed);
        final.AttemptCount.Should().Be(5);
        final.NextAttemptAt.Should().BeNull();
        SendCount.Should().Be(5);
    }

    [Fact]
    public async Task PdfGenerationThrowing_IsAFailedAttempt_NotLeftPending()
    {
        var (_, _, row) = await SeedAsync();
        _pdfService
            .GenerateAsync(Arg.Any<Guid>(), Arg.Any<Guid>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("render failed"));

        await DispatchAsync();

        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Failed);
        saved.NextAttemptAt.Should().Be(Start.AddMinutes(1));
        saved.LockedUntil.Should().BeNull();
        SendCount.Should().Be(0);
    }

    [Theory]
    [InlineData(InvoiceStatus.Paid, false)]
    [InlineData(InvoiceStatus.Cancelled, false)]
    [InlineData(InvoiceStatus.Overdue, true)]
    public async Task NoLongerOwed_EndsFailedWithNoRetry_WithoutPdfOrSend(InvoiceStatus status, bool archived)
    {
        var (_, _, row) = await SeedAsync(status, archived);

        await DispatchAsync();

        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Failed);
        saved.NextAttemptAt.Should().BeNull();
        saved.LockedUntil.Should().BeNull();
        _pdfService.ReceivedCalls().Should().BeEmpty();
        SendCount.Should().Be(0);
    }

    [Fact]
    public async Task MissingInvoice_EndsFailedWithNoRetry()
    {
        var (invoice, _, row) = await SeedAsync();
        using (var scope = _scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
            db.Invoices.Remove(await db.Invoices.SingleAsync(i => i.Id == invoice.Id));
            await db.SaveChangesAsync();
        }

        await DispatchAsync();

        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Failed);
        saved.NextAttemptAt.Should().BeNull();
        _pdfService.ReceivedCalls().Should().BeEmpty();
        SendCount.Should().Be(0);
    }

    [Fact]
    public async Task ConcurrentIdempotentRequest_IsRescheduled()
    {
        var (_, _, row) = await SeedAsync();
        // ResendEmailSender surfaces concurrent_idempotent_requests as an ordinary failure.
        SendThrows(new InvalidOperationException("409 concurrent_idempotent_requests"));

        await DispatchAsync();

        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Failed);
        saved.NextAttemptAt.Should().Be(Start.AddMinutes(1));
    }

    [Fact]
    public async Task ReusedIdempotencyKey_EndsFailedWithNoRetry()
    {
        var (_, _, row) = await SeedAsync();
        SendThrows(new IdempotencyKeyReusedException("409 invalid_idempotent_request"));

        await DispatchAsync();

        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Failed);
        saved.NextAttemptAt.Should().BeNull();
        saved.LockedUntil.Should().BeNull();
    }

    [Fact]
    public async Task ExpiredPendingRowWithAllAttemptsUsed_BecomesFailed_WithoutSending()
    {
        var (_, _, row) = await SeedAsync(attemptCount: 5, lockedUntil: Start.AddSeconds(-1));

        await DispatchAsync();

        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Failed);
        saved.NextAttemptAt.Should().BeNull();
        saved.LockedUntil.Should().BeNull();
        SendCount.Should().Be(0);
    }

    [Theory]
    // Another claim took over the row (attempt count moved on).
    [InlineData(NotificationStatus.Pending, 2)]
    // Someone else already recorded it as Sent.
    [InlineData(NotificationStatus.Sent, 1)]
    public async Task OutcomeOfASupersededAttempt_IsNotRecorded(NotificationStatus statusNow, int attemptCountNow)
    {
        var (_, _, row) = await SeedAsync();
        _emailSender
            .SendAsync(default!, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(async _ =>
            {
                using var scope = _scopeFactory.CreateScope();
                var db = scope.ServiceProvider.GetRequiredService<TestApplicationDbContext>();
                var current = await db.Notifications.SingleAsync(n => n.Id == row.Id);
                current.Status = statusNow;
                current.AttemptCount = attemptCountNow;
                await db.SaveChangesAsync();
                throw new InvalidOperationException("late failure");
            });

        await DispatchAsync();

        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(statusNow);
        saved.AttemptCount.Should().Be(attemptCountNow);
        saved.NextAttemptAt.Should().Be(Start);
    }

    [Fact]
    public async Task Shutdown_DuringSend_LeavesTheClaimInPlace()
    {
        var (_, _, row) = await SeedAsync();
        using var stopping = new CancellationTokenSource();
        _emailSender
            .SendAsync(default!, default!, default!, default!, default, default)
            .ReturnsForAnyArgs(_ =>
            {
                stopping.Cancel();
                return Task.FromCanceled(stopping.Token);
            });

        var act = () => DispatchAsync(stopping.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Pending);
        saved.LockedUntil.Should().Be(Start.AddMinutes(5));
    }

    [Fact]
    public async Task ProviderTimeout_IsAFailedAttempt_NotAShutdown()
    {
        var (_, _, row) = await SeedAsync();
        SendThrows(new TaskCanceledException("HttpClient timeout"));

        await DispatchAsync();

        var saved = await ReloadAsync(row.Id);
        saved.Status.Should().Be(NotificationStatus.Failed);
        saved.NextAttemptAt.Should().Be(Start.AddMinutes(1));
    }
}
