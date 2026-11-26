namespace InvoiceTracker.Infrastructure.Messaging;

/// <summary>
/// In-process signal that <see cref="KafkaTopicProvisioner"/> has provisioned the overdue topic.
/// The relay and the consumer wait for it before producing or consuming.
/// </summary>
public sealed class OverdueTopicReadiness
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public void MarkReady() => _ready.TrySetResult();

    public Task WaitAsync(CancellationToken cancellationToken) => _ready.Task.WaitAsync(cancellationToken);
}
