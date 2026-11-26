using Confluent.Kafka;
using Confluent.Kafka.Admin;
using FluentAssertions;
using InvoiceTracker.Infrastructure.Messaging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using NSubstitute;
using NSubstitute.ExceptionExtensions;

namespace InvoiceTracker.UnitTests.Kafka;

public class KafkaTopicProvisionerTests
{
    private const string Topic = "overdue-test";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    private readonly IAdminClient _admin = Substitute.For<IAdminClient>();
    private readonly OverdueTopicReadiness _readiness = new();

    private static Metadata WithTopic(int? partitions) => new(
        new List<BrokerMetadata>(),
        partitions is null
            ? new List<TopicMetadata>()
            : new List<TopicMetadata>
            {
                new(
                    Topic,
                    Enumerable.Range(0, partitions.Value)
                        .Select(i => new PartitionMetadata(i, 1, new[] { 1 }, new[] { 1 }, new Error(ErrorCode.NoError)))
                        .ToList(),
                    new Error(ErrorCode.NoError))
            },
        1,
        "broker");

    private async Task RunUntilReadyAsync()
    {
        using var provisioner = new KafkaTopicProvisioner(
            _admin,
            Options.Create(new KafkaSettings { OverdueTopic = Topic }),
            _readiness,
            NullLogger<KafkaTopicProvisioner>.Instance,
            TimeSpan.FromMilliseconds(10));

        await provisioner.StartAsync(CancellationToken.None);
        await _readiness.WaitAsync(CancellationToken.None).WaitAsync(Timeout);
        await provisioner.StopAsync(CancellationToken.None);
    }

    [Fact]
    public async Task MissingTopic_IsCreatedWithThreePartitionsAndOneReplica()
    {
        _admin.GetMetadata(Arg.Any<TimeSpan>()).Returns(WithTopic(null));

        await RunUntilReadyAsync();

        await _admin.Received(1).CreateTopicsAsync(
            Arg.Is<IEnumerable<TopicSpecification>>(specs =>
                specs.Single().Name == Topic
                && specs.Single().NumPartitions == 3
                && specs.Single().ReplicationFactor == 1),
            Arg.Any<CreateTopicsOptions>());
    }

    [Fact]
    public async Task TopicWithFewerPartitions_IsIncreased()
    {
        _admin.GetMetadata(Arg.Any<TimeSpan>()).Returns(WithTopic(1));

        await RunUntilReadyAsync();

        await _admin.Received(1).CreatePartitionsAsync(
            Arg.Is<IEnumerable<PartitionsSpecification>>(specs =>
                specs.Single().Topic == Topic && specs.Single().IncreaseTo == 3),
            Arg.Any<CreatePartitionsOptions>());
    }

    [Theory]
    [InlineData(3)]
    [InlineData(6)]
    public async Task TopicWithEnoughPartitions_IsLeftAlone(int partitions)
    {
        _admin.GetMetadata(Arg.Any<TimeSpan>()).Returns(WithTopic(partitions));

        await RunUntilReadyAsync();

        await _admin.DidNotReceiveWithAnyArgs().CreateTopicsAsync(default!, default);
        await _admin.DidNotReceiveWithAnyArgs().CreatePartitionsAsync(default!, default);
    }

    [Fact]
    public async Task TopicAlreadyExists_IsSuccess()
    {
        _admin.GetMetadata(Arg.Any<TimeSpan>()).Returns(WithTopic(null));
        _admin.CreateTopicsAsync(default!, default).ReturnsForAnyArgs(Task.FromException(new CreateTopicsException(
            new List<CreateTopicReport>
            {
                new() { Topic = Topic, Error = new Error(ErrorCode.TopicAlreadyExists) }
            })));

        await RunUntilReadyAsync();

        await _admin.ReceivedWithAnyArgs(1).CreateTopicsAsync(default!, default);
    }

    [Fact]
    public async Task PartitionsAlreadyIncreasedByAnotherInstance_IsSuccess()
    {
        _admin.GetMetadata(Arg.Any<TimeSpan>()).Returns(WithTopic(1), WithTopic(3));
        _admin.CreatePartitionsAsync(default!, default).ReturnsForAnyArgs(Task.FromException(
            new CreatePartitionsException(new List<CreatePartitionsReport>
            {
                new() { Topic = Topic, Error = new Error(ErrorCode.InvalidPartitions) }
            })));

        await RunUntilReadyAsync();

        await _admin.ReceivedWithAnyArgs(1).CreatePartitionsAsync(default!, default);
    }

    [Fact]
    public async Task UnavailableBroker_IsRetried_AndReadinessIsSignalledOnlyAfterSuccess()
    {
        var calls = 0;
        var readyDuringFailures = false;
        _admin.GetMetadata(Arg.Any<TimeSpan>()).Returns(_ =>
        {
            readyDuringFailures |= _readiness.WaitAsync(CancellationToken.None).IsCompleted;
            return ++calls < 3 ? throw new KafkaException(ErrorCode.Local_Transport) : WithTopic(3);
        });

        await RunUntilReadyAsync();

        calls.Should().Be(3);
        readyDuringFailures.Should().BeFalse();
    }

    [Fact]
    public async Task StoppingWhileTheBrokerIsUnavailable_DoesNotFault()
    {
        _admin.GetMetadata(Arg.Any<TimeSpan>()).Throws(new KafkaException(ErrorCode.Local_Transport));
        using var provisioner = new KafkaTopicProvisioner(
            _admin,
            Options.Create(new KafkaSettings()),
            _readiness,
            NullLogger<KafkaTopicProvisioner>.Instance);

        await provisioner.StartAsync(CancellationToken.None);
        await Task.Delay(100);
        await provisioner.StopAsync(CancellationToken.None).WaitAsync(Timeout);

        provisioner.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
        _readiness.WaitAsync(CancellationToken.None).IsCompleted.Should().BeFalse();
    }

    [Fact]
    public void ProducerIsIdempotent_RequiresAllAcks_AndTimesOutAfterTenSeconds()
    {
        var config = KafkaEventPublisher.BuildConfig(new KafkaSettings { BootstrapServers = "kafka:1" });

        config.BootstrapServers.Should().Be("kafka:1");
        config.EnableIdempotence.Should().BeTrue();
        config.Acks.Should().Be(Acks.All);
        config.MessageTimeoutMs.Should().Be(10000);
    }
}
