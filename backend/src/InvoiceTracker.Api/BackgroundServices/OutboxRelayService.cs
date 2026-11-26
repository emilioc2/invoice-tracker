using System.Text.Json;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Infrastructure.Messaging;
using Microsoft.Extensions.Options;

namespace InvoiceTracker.Api.BackgroundServices;

/// <summary>
/// Publishes unprocessed OutboxMessages to Kafka via <see cref="IEventPublisher"/> (the only thing
/// in this pipeline that talks to Kafka's producer side). Communicates with
/// <c>OverdueInvoiceScannerService</c> only via the OutboxMessages table.
///
/// Rows are claimed with row locks held until the batch commits, so instances never publish the same
/// row at the same time. Delivery is at-least-once: if a batch does not commit after publishing, it
/// is published again. A failed publish is retried with backoff and never abandoned.
/// </summary>
public class OutboxRelayService : BackgroundService
{
    private const int BatchSize = 20;
    private const int MaxConsecutiveFailures = 3;

    private static readonly TimeSpan FirstRetryDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromHours(1);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly KafkaSettings _settings;
    private readonly OverdueTopicReadiness _topicReadiness;
    private readonly ILogger<OutboxRelayService> _logger;
    private readonly TimeSpan _interval;
    private readonly TimeProvider _timeProvider;

    public OutboxRelayService(
        IServiceScopeFactory scopeFactory,
        IConfiguration configuration,
        IOptions<KafkaSettings> settings,
        OverdueTopicReadiness topicReadiness,
        ILogger<OutboxRelayService> logger,
        TimeProvider? timeProvider = null)
    {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _topicReadiness = topicReadiness;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;

        var seconds = configuration.GetValue<int?>("Kafka:OutboxRelayIntervalSeconds") ?? 15;
        _interval = TimeSpan.FromSeconds(seconds);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _topicReadiness.WaitAsync(stoppingToken);

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await RelayAsync(stoppingToken);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Outbox relay pass failed; will retry next tick.");
            }

            try
            {
                await Task.Delay(_interval, stoppingToken);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private DateTime UtcNow => _timeProvider.GetUtcNow().UtcDateTime;

    /// <summary>
    /// One scheduled pass: batches until no row is eligible, ending early after too many publishes in
    /// a row have failed (Kafka is probably unavailable).
    /// </summary>
    private async Task RelayAsync(CancellationToken cancellationToken)
    {
        var consecutiveFailures = 0;

        while (!cancellationToken.IsCancellationRequested && consecutiveFailures < MaxConsecutiveFailures)
        {
            // A fresh scope and transaction per batch.
            using var scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();
            var publisher = scope.ServiceProvider.GetRequiredService<IEventPublisher>();

            await using var transaction = await dbContext.BeginTransactionAsync(cancellationToken);

            var batch = await dbContext.ClaimOutboxMessagesAsync(UtcNow, BatchSize, cancellationToken);
            if (batch.Count == 0)
            {
                return;
            }

            foreach (var message in batch)
            {
                if (cancellationToken.IsCancellationRequested || consecutiveFailures >= MaxConsecutiveFailures)
                {
                    break;
                }

                consecutiveFailures = await TryPublishAsync(publisher, message, cancellationToken)
                    ? 0
                    : consecutiveFailures + 1;
            }

            // Not cancellable: record what was already published, even if stopping.
            await dbContext.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
    }

    private async Task<bool> TryPublishAsync(
        IEventPublisher publisher, OutboxMessage message, CancellationToken cancellationToken)
    {
        try
        {
            var key = ExtractMessageKey(message.Payload) ?? message.Id.ToString();

            await publisher.PublishAsync(_settings.OverdueTopic, key, message.Payload, cancellationToken);

            message.ProcessedAt = UtcNow;
            message.NextAttemptAt = null;
            return true;
        }
        // A shutdown is not a failed attempt.
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            message.AttemptCount++;
            message.NextAttemptAt = UtcNow + RetryDelay(message.AttemptCount);

            _logger.LogWarning(ex,
                "Failed to publish outbox message {MessageId} (attempt {Attempt}); retrying after {NextAttemptAt}.",
                message.Id, message.AttemptCount, message.NextAttemptAt);
            return false;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    // 15 s doubling per failed attempt, capped at one hour.
    private static TimeSpan RetryDelay(int attemptCount) => TimeSpan.FromSeconds(Math.Min(
        FirstRetryDelay.TotalSeconds * Math.Pow(2, attemptCount - 1),
        MaxRetryDelay.TotalSeconds));

    /// <summary>
    /// Pulls the Kafka message key (InvoiceId, per the event contract) out of the payload JSON
    /// without needing to know the specific event-type shape — every event this pipeline
    /// currently produces carries an "invoiceId" field.
    /// </summary>
    private static string? ExtractMessageKey(string payload)
    {
        using var document = JsonDocument.Parse(payload);

        return document.RootElement.TryGetProperty("invoiceId", out var invoiceIdProperty)
            ? invoiceIdProperty.GetString()
            : null;
    }
}
