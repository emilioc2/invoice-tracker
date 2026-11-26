using Confluent.Kafka;
using Confluent.Kafka.Admin;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace InvoiceTracker.Infrastructure.Messaging;

/// <summary>
/// Creates the overdue topic at startup, or grows it to the configured partition count, retrying
/// until Kafka is reachable. Safe to run in several instances at once. Startup and the HTTP API do
/// not wait for it.
/// </summary>
public class KafkaTopicProvisioner : BackgroundService
{
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(5);

    private readonly IAdminClient _adminClient;
    private readonly KafkaSettings _settings;
    private readonly OverdueTopicReadiness _readiness;
    private readonly ILogger<KafkaTopicProvisioner> _logger;
    private readonly TimeSpan _retryDelay;

    public KafkaTopicProvisioner(
        IAdminClient adminClient,
        IOptions<KafkaSettings> settings,
        OverdueTopicReadiness readiness,
        ILogger<KafkaTopicProvisioner> logger,
        TimeSpan? retryDelay = null)
    {
        _adminClient = adminClient;
        _settings = settings.Value;
        _readiness = readiness;
        _logger = logger;
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(5);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // GetMetadata blocks, so get off the startup path first.
        await Task.Yield();

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ProvisionAsync();
                _readiness.MarkReady();
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Could not provision Kafka topic {Topic}; retrying in {Delay}.",
                    _settings.OverdueTopic, _retryDelay);
            }

            await Task.Delay(_retryDelay, stoppingToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private async Task ProvisionAsync()
    {
        var topic = _settings.OverdueTopic;
        var partitions = _settings.OverdueTopicPartitions;
        var existing = GetPartitionCount();

        if (existing is null)
        {
            try
            {
                await _adminClient.CreateTopicsAsync(new[]
                {
                    new TopicSpecification { Name = topic, NumPartitions = partitions, ReplicationFactor = 1 }
                });
                _logger.LogInformation("Created Kafka topic {Topic} with {Partitions} partitions.", topic, partitions);
            }
            catch (CreateTopicsException ex)
                when (ex.Results.All(r => r.Error.Code == ErrorCode.TopicAlreadyExists))
            {
                // Another instance created it first.
            }
        }
        else if (existing < partitions)
        {
            try
            {
                await _adminClient.CreatePartitionsAsync(new[]
                {
                    new PartitionsSpecification { Topic = topic, IncreaseTo = partitions }
                });
                _logger.LogInformation(
                    "Increased Kafka topic {Topic} from {Existing} to {Partitions} partitions.", topic, existing, partitions);
            }
            // Fails if another instance got there first, which the re-read confirms.
            catch (CreatePartitionsException) when (GetPartitionCount() >= partitions)
            {
            }
        }
    }

    // Asks for all topics: naming one in a metadata request can make a broker auto-create it.
    private int? GetPartitionCount()
    {
        var metadata = _adminClient.GetMetadata(RequestTimeout)
            .Topics.FirstOrDefault(t => t.Topic == _settings.OverdueTopic);

        if (metadata is null)
        {
            return null;
        }

        if (metadata.Error.IsError)
        {
            throw new KafkaException(metadata.Error);
        }

        return metadata.Partitions.Count;
    }
}
