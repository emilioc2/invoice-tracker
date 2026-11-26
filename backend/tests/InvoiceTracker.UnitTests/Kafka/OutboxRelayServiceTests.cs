using FluentAssertions;
using InvoiceTracker.Api.BackgroundServices;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Infrastructure.Messaging;
using InvoiceTracker.UnitTests.TestSupport;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace InvoiceTracker.UnitTests.Kafka;

/// <summary>
/// Unit tests for <see cref="OutboxRelayService"/> per architecture.md's test plan: publishes
/// unprocessed outbox rows via a mocked <see cref="IEventPublisher"/> (no real Kafka broker),
/// marks them processed only on confirmed success, and leaves a failed publish for the next tick
/// to retry.
/// </summary>
public class OutboxRelayServiceTests
{
    private static readonly DateTimeOffset Now = new(2026, 3, 15, 12, 0, 0, TimeSpan.Zero);

    private static OutboxRelayService CreateRelay(
        IServiceScopeFactory scopeFactory,
        TimeProvider? timeProvider = null,
        KafkaSettings? settings = null,
        OverdueTopicReadiness? readiness = null)
    {
        var configuration = new ConfigurationBuilder().Build();
        return new OutboxRelayService(
            scopeFactory,
            configuration,
            Options.Create(settings ?? new KafkaSettings()),
            readiness ?? new OverdueTopicReadiness(),
            NullLogger<OutboxRelayService>.Instance,
            timeProvider);
    }

    /// <summary>Rows keyed "0", "1", ... in OccurredAt order.</summary>
    private static async Task SeedAsync(
        IServiceScopeFactory scopeFactory, int count, int attemptCount = 0, DateTime? nextAttemptAt = null)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        db.OutboxMessages.AddRange(Enumerable.Range(0, count).Select(i => new OutboxMessage
        {
            Id = Guid.NewGuid(),
            Type = "InvoiceOverdue",
            Payload = $$"""{"invoiceId":"{{i}}"}""",
            OccurredAt = Now.UtcDateTime.AddHours(-1).AddSeconds(i),
            AttemptCount = attemptCount,
            NextAttemptAt = nextAttemptAt
        }));
        await db.SaveChangesAsync();
    }

    private static async Task<List<OutboxMessage>> LoadAsync(IServiceScopeFactory scopeFactory)
    {
        using var scope = scopeFactory.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        return await db.OutboxMessages.OrderBy(m => m.OccurredAt).ToListAsync();
    }

    /// <summary>A publisher that fails for the given keys and records every key it is asked for.</summary>
    private static (IEventPublisher Publisher, List<string> Keys) PublisherFailingFor(Func<string, bool> fails)
    {
        var keys = new List<string>();
        var publisher = Substitute.For<IEventPublisher>();
        publisher
            .PublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(call =>
            {
                var key = call.ArgAt<string>(1);
                keys.Add(key);
                return fails(key) ? Task.FromException(new InvalidOperationException("down")) : Task.CompletedTask;
            });
        return (publisher, keys);
    }

    private static (IServiceScopeFactory ScopeFactory, TestDbProbe Probe) Build(IEventPublisher publisher)
    {
        var probe = new TestDbProbe();
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory(services =>
        {
            services.AddSingleton(publisher);
            services.AddSingleton(probe);
        });
        return (scopeFactory, probe);
    }

    [Fact]
    public async Task ClaimsBatchesOfTwenty_UntilNoneIsEligible_CommittingEachBatch()
    {
        var (publisher, keys) = PublisherFailingFor(_ => false);
        var (scopeFactory, probe) = Build(publisher);
        await SeedAsync(scopeFactory, 45);

        await RelayAsync(CreateRelay(scopeFactory, new SettableTimeProvider { UtcNow = Now }));

        keys.Should().Equal(Enumerable.Range(0, 45).Select(i => i.ToString()));
        probe.ClaimBatchSizes.Should().Equal(20, 20, 20, 20);
        probe.Commits.Should().Be(3);
        (await LoadAsync(scopeFactory)).Should().OnlyContain(m => m.ProcessedAt == Now.UtcDateTime);
    }

    [Fact]
    public async Task FailedPublish_SchedulesARetry_AndTheNextRowIsStillAttempted()
    {
        var (publisher, keys) = PublisherFailingFor(key => key == "0");
        var (scopeFactory, _) = Build(publisher);
        await SeedAsync(scopeFactory, 2);

        await RelayAsync(CreateRelay(scopeFactory, new SettableTimeProvider { UtcNow = Now }));

        keys.Should().Equal("0", "1");
        var rows = await LoadAsync(scopeFactory);
        rows[0].ProcessedAt.Should().BeNull();
        rows[0].AttemptCount.Should().Be(1);
        rows[0].NextAttemptAt.Should().Be(Now.UtcDateTime.AddSeconds(15));
        rows[1].ProcessedAt.Should().NotBeNull();
        rows[1].AttemptCount.Should().Be(0);
    }

    [Theory]
    [InlineData(0, 15)]
    [InlineData(1, 30)]
    [InlineData(2, 60)]
    [InlineData(7, 1920)]
    [InlineData(8, 3600)]
    [InlineData(5000, 3600)]
    public async Task RetryDelayDoublesUpToOneHour_AndARowIsNeverAbandoned(int previousAttempts, int delaySeconds)
    {
        var (publisher, keys) = PublisherFailingFor(_ => true);
        var (scopeFactory, _) = Build(publisher);
        await SeedAsync(scopeFactory, 1, previousAttempts, Now.UtcDateTime);

        await RelayAsync(CreateRelay(scopeFactory, new SettableTimeProvider { UtcNow = Now }));

        keys.Should().ContainSingle();
        var row = (await LoadAsync(scopeFactory)).Single();
        row.AttemptCount.Should().Be(previousAttempts + 1);
        row.NextAttemptAt.Should().Be(Now.UtcDateTime.AddSeconds(delaySeconds));
    }

    [Fact]
    public async Task ARowWaitingForItsRetry_IsNotAttemptedUntilDue()
    {
        var (publisher, keys) = PublisherFailingFor(_ => false);
        var (scopeFactory, _) = Build(publisher);
        await SeedAsync(scopeFactory, 1, 1, Now.UtcDateTime.AddSeconds(1));
        var clock = new SettableTimeProvider { UtcNow = Now };
        var relay = CreateRelay(scopeFactory, clock);

        await RelayAsync(relay);
        keys.Should().BeEmpty();

        clock.UtcNow = Now.AddSeconds(1);
        await RelayAsync(relay);
        keys.Should().ContainSingle();
        (await LoadAsync(scopeFactory)).Single().ProcessedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task ThreeConsecutiveFailuresEndThePass_KeepingEarlierSuccesses()
    {
        var (publisher, keys) = PublisherFailingFor(key => key != "0");
        var (scopeFactory, probe) = Build(publisher);
        await SeedAsync(scopeFactory, 30);

        await RelayAsync(CreateRelay(scopeFactory, new SettableTimeProvider { UtcNow = Now }));

        keys.Should().Equal("0", "1", "2", "3");
        probe.Commits.Should().Be(1);
        var rows = await LoadAsync(scopeFactory);
        rows[0].ProcessedAt.Should().NotBeNull();
        rows.Skip(4).Should().OnlyContain(m => m.ProcessedAt == null && m.AttemptCount == 0);
    }

    [Fact]
    public async Task ConsecutiveFailuresAreCountedAcrossBatches()
    {
        var (publisher, keys) = PublisherFailingFor(key => int.Parse(key) is 18 or 19 or 20);
        var (scopeFactory, probe) = Build(publisher);
        await SeedAsync(scopeFactory, 30);

        await RelayAsync(CreateRelay(scopeFactory, new SettableTimeProvider { UtcNow = Now }));

        keys.Should().HaveCount(21);
        probe.Commits.Should().Be(2);
        var rows = await LoadAsync(scopeFactory);
        rows.Count(m => m.ProcessedAt != null).Should().Be(18);
        rows.Skip(21).Should().OnlyContain(m => m.ProcessedAt == null && m.AttemptCount == 0);
    }

    [Fact]
    public async Task ASuccessResetsTheConsecutiveFailureCount()
    {
        // Two failures then a success, repeatedly: never three in a row.
        var (publisher, keys) = PublisherFailingFor(key => int.Parse(key) % 3 != 2);
        var (scopeFactory, _) = Build(publisher);
        await SeedAsync(scopeFactory, 30);

        await RelayAsync(CreateRelay(scopeFactory, new SettableTimeProvider { UtcNow = Now }));

        keys.Should().HaveCount(30);
    }

    [Fact]
    public async Task PublishesToTheConfiguredTopic()
    {
        var (publisher, _) = PublisherFailingFor(_ => false);
        var (scopeFactory, _) = Build(publisher);
        await SeedAsync(scopeFactory, 1);

        await RelayAsync(CreateRelay(scopeFactory, settings: new KafkaSettings { OverdueTopic = "custom-topic" }));

        await publisher.Received(1).PublishAsync(
            "custom-topic", "0", Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task NothingIsClaimedOrPublished_BeforeTheTopicIsReady()
    {
        var published = new TaskCompletionSource();
        var publisher = Substitute.For<IEventPublisher>();
        publisher
            .PublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .Returns(_ =>
            {
                published.TrySetResult();
                return Task.CompletedTask;
            });
        var (scopeFactory, probe) = Build(publisher);
        await SeedAsync(scopeFactory, 1);
        var readiness = new OverdueTopicReadiness();
        using var relay = CreateRelay(scopeFactory, readiness: readiness);

        await relay.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        probe.ClaimBatchSizes.Should().BeEmpty();
        published.Task.IsCompleted.Should().BeFalse();

        readiness.MarkReady();
        await published.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await relay.StopAsync(CancellationToken.None);
    }

    private static async Task RelayAsync(OutboxRelayService relay)
    {
        await PrivateMethodInvoker.InvokeAsync(relay, "RelayAsync", CancellationToken.None);
    }

    [Fact]
    public async Task UnprocessedOutboxRow_IsPublished_KeyedByInvoiceId_AndMarkedProcessed()
    {
        var publisher = Substitute.For<IEventPublisher>();
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory(
            services => services.AddSingleton(publisher));

        var invoiceId = Guid.NewGuid();
        var payload = $$"""{"eventId":"{{Guid.NewGuid()}}","invoiceId":"{{invoiceId}}"}""";
        Guid messageId;

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var message = new OutboxMessage
            {
                Id = Guid.NewGuid(),
                Type = "InvoiceOverdue",
                Payload = payload,
                OccurredAt = DateTime.UtcNow,
                ProcessedAt = null
            };
            messageId = message.Id;
            db.OutboxMessages.Add(message);
            await db.SaveChangesAsync();
        }

        var relay = CreateRelay(scopeFactory);
        await RelayAsync(relay);

        await publisher.Received(1).PublishAsync(
            "invoice-overdue", invoiceId.ToString(), payload, Arg.Any<CancellationToken>());

        using var verifyScope = scopeFactory.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var reloaded = await verifyDb.OutboxMessages.SingleAsync(m => m.Id == messageId);
        reloaded.ProcessedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task AlreadyProcessedOutboxRow_IsNeverRePublished()
    {
        var publisher = Substitute.For<IEventPublisher>();
        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory(
            services => services.AddSingleton(publisher));

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            db.OutboxMessages.Add(new OutboxMessage
            {
                Id = Guid.NewGuid(),
                Type = "InvoiceOverdue",
                Payload = $$"""{"invoiceId":"{{Guid.NewGuid()}}"}""",
                OccurredAt = DateTime.UtcNow.AddMinutes(-5),
                ProcessedAt = DateTime.UtcNow.AddMinutes(-4)
            });
            await db.SaveChangesAsync();
        }

        var relay = CreateRelay(scopeFactory);
        await RelayAsync(relay);

        await publisher.DidNotReceive().PublishAsync(
            Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task FailedPublish_LeavesRowUnprocessed_ForRetryOnNextTick()
    {
        var publisher = Substitute.For<IEventPublisher>();
        publisher
            .PublishAsync(Arg.Any<string>(), Arg.Any<string>(), Arg.Any<string>(), Arg.Any<CancellationToken>())
            .ThrowsAsync(new InvalidOperationException("Kafka broker unavailable"));

        var scopeFactory = ScopeFactoryHelper.BuildScopeFactory(
            services => services.AddSingleton(publisher));

        var invoiceId = Guid.NewGuid();
        Guid messageId;

        using (var scope = scopeFactory.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var message = new OutboxMessage
            {
                Id = Guid.NewGuid(),
                Type = "InvoiceOverdue",
                Payload = $$"""{"invoiceId":"{{invoiceId}}"}""",
                OccurredAt = DateTime.UtcNow,
                ProcessedAt = null
            };
            messageId = message.Id;
            db.OutboxMessages.Add(message);
            await db.SaveChangesAsync();
        }

        var relay = CreateRelay(scopeFactory);

        // Must not throw out of RelayAsync — a publish failure is swallowed/logged so the rest of
        // the batch (and the next tick) still get a chance.
        var act = async () => await RelayAsync(relay);
        await act.Should().NotThrowAsync();

        using var verifyScope = scopeFactory.CreateScope();
        var verifyDb = verifyScope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
        var reloaded = await verifyDb.OutboxMessages.SingleAsync(m => m.Id == messageId);
        reloaded.ProcessedAt.Should().BeNull();
    }
}
