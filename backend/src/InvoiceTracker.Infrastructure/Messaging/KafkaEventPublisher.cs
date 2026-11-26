using Confluent.Kafka;
using InvoiceTracker.Application.Common.Interfaces;
using Microsoft.Extensions.Options;

namespace InvoiceTracker.Infrastructure.Messaging;

/// <summary>
/// Thin Kafka-backed adapter for <see cref="IEventPublisher"/>. Only ever called from
/// <c>OutboxRelayService</c> — never directly from a command/query handler — per this project's
/// transactional-outbox convention. The underlying <see cref="IProducer{TKey,TValue}"/> is
/// thread-safe and meant to be long-lived, so this is registered as a singleton and its one
/// producer instance reused for the life of the process.
/// </summary>
public class KafkaEventPublisher : IEventPublisher, IAsyncDisposable
{
    private readonly IProducer<string, string> _producer;

    public KafkaEventPublisher(IOptions<KafkaSettings> options)
    {
        _producer = new ProducerBuilder<string, string>(BuildConfig(options.Value)).Build();
    }

    // Idempotence only removes duplicates from the producer's own retries; a publish not acknowledged
    // within the timeout counts as failed and is retried by the relay.
    public static ProducerConfig BuildConfig(KafkaSettings settings) => new()
    {
        BootstrapServers = settings.BootstrapServers,
        EnableIdempotence = true,
        Acks = Acks.All,
        MessageTimeoutMs = 10000
    };

    public async Task PublishAsync(string topic, string key, string payload, CancellationToken cancellationToken = default)
    {
        await _producer.ProduceAsync(
            topic,
            new Message<string, string> { Key = key, Value = payload },
            cancellationToken);
    }

    public ValueTask DisposeAsync()
    {
        // Give in-flight sends a chance to land before the process exits.
        _producer.Flush(TimeSpan.FromSeconds(5));
        _producer.Dispose();
        return ValueTask.CompletedTask;
    }
}
