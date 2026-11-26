using System.Text.Json;
using Confluent.Kafka;
using InvoiceTracker.Application.Common.Interfaces;
using InvoiceTracker.Application.Invoices.Common;
using InvoiceTracker.Domain.Entities;
using InvoiceTracker.Domain.Enums;
using InvoiceTracker.Domain.Events;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Npgsql;

namespace InvoiceTracker.Infrastructure.Messaging;

/// <summary>
/// Subscribed to the <c>invoice-overdue</c> topic. Ingests events only: it records what must be sent
/// as a <see cref="Notification"/> row, and <see cref="OverdueReminderDispatcher"/> owns delivery and
/// retry. Kafka is not a retry mechanism here: an uncommitted offset is not redelivered to a running
/// consumer, and committing a later message on the partition commits past it. So an offset is
/// committed only once its event is recorded (or needs no record), and a failure to record it seeks
/// back to the same offset before anything later is consumed.
/// </summary>
public class OverdueNotificationConsumer : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly TimeSpan IngestRetryDelay = TimeSpan.FromSeconds(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly KafkaSettings _settings;
    private readonly OverdueTopicReadiness _topicReadiness;
    private readonly ILogger<OverdueNotificationConsumer> _logger;

    public OverdueNotificationConsumer(
        IServiceScopeFactory scopeFactory,
        IOptions<KafkaSettings> settings,
        OverdueTopicReadiness topicReadiness,
        ILogger<OverdueNotificationConsumer> logger)
    {
        _scopeFactory = scopeFactory;
        _settings = settings.Value;
        _topicReadiness = topicReadiness;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await _topicReadiness.WaitAsync(stoppingToken);

        // Confluent.Kafka's Consume() is a blocking synchronous call with no async overload, so
        // it needs to run on its own thread-pool thread rather than directly on the async
        // ExecuteAsync continuation.
        await Task.Run(() => ConsumeLoop(stoppingToken), stoppingToken);
    }

    private void ConsumeLoop(CancellationToken stoppingToken)
    {
        // Auto-commit would advance the offset as soon as Consume() returned a message, whether or
        // not it had been recorded. Offsets are committed manually in HandleMessageAsync.
        var config = new ConsumerConfig
        {
            BootstrapServers = _settings.BootstrapServers,
            GroupId = _settings.ConsumerGroupId,
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false
        };

        using var consumer = new ConsumerBuilder<string, string>(config).Build();
        consumer.Subscribe(_settings.OverdueTopic);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                ConsumeResult<string, string>? result;
                try
                {
                    result = consumer.Consume(stoppingToken);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (ConsumeException ex)
                {
                    _logger.LogError(ex, "Kafka consume error on topic {Topic}; will keep retrying.", _settings.OverdueTopic);
                    continue;
                }

                if (result?.Message is null)
                {
                    continue;
                }

                // Deliberately synchronous-wait: this loop already runs on its own dedicated
                // thread (see ExecuteAsync), and Confluent.Kafka's own Consume() call is
                // itself blocking, so there's no async context above this to free up.
                HandleMessageAsync(consumer, result, stoppingToken).GetAwaiter().GetResult();
            }
        }
        finally
        {
            consumer.Close();
        }
    }

    /// <summary>
    /// Ingests one message and commits its offset. On failure, commits nothing, rewinds the consumer
    /// to this offset and waits, so the next Consume() returns the same message again.
    /// </summary>
    private async Task HandleMessageAsync(
        IConsumer<string, string> consumer,
        ConsumeResult<string, string> result,
        CancellationToken cancellationToken)
    {
        try
        {
            await IngestAsync(result.Message.Value, cancellationToken);
            consumer.Commit(result);
        }
        catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(
                ex,
                "Failed to ingest invoice-overdue message at offset {Offset}; retrying in {Delay}.",
                result.Offset, IngestRetryDelay);

            try
            {
                consumer.Seek(result.TopicPartitionOffset);
            }
            catch (KafkaException seekException)
            {
                // E.g. the partition was reassigned; the offset is still uncommitted, so whoever
                // owns the partition next starts from it.
                _logger.LogWarning(seekException, "Could not seek back to offset {Offset}.", result.Offset);
            }

            await Task.Delay(IngestRetryDelay, cancellationToken)
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
        catch (Exception)
        {
            // Shutting down mid-ingest: leave the offset uncommitted for the next start.
        }
    }

    /// <summary>
    /// Returning means the message is handled and its offset may be committed; throwing means it
    /// must be processed again.
    /// </summary>
    private async Task IngestAsync(string payload, CancellationToken cancellationToken)
    {
        InvoiceOverdueEvent? @event;
        try
        {
            @event = JsonSerializer.Deserialize<InvoiceOverdueEvent>(payload, JsonOptions);
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex, "Could not deserialize invoice-overdue payload: {Payload}", payload);
            return;
        }

        if (@event is null)
        {
            _logger.LogWarning("Could not deserialize invoice-overdue payload: {Payload}", payload);
            return;
        }

        using var scope = _scopeFactory.CreateScope();
        var dbContext = scope.ServiceProvider.GetRequiredService<IApplicationDbContext>();

        if (await dbContext.Notifications.AnyAsync(n => n.SourceEventId == @event.EventId, cancellationToken))
        {
            _logger.LogInformation("Notification for event {EventId} already recorded; skipping.", @event.EventId);
            return;
        }

        // Scoped by both invoiceId and businessId. The amounts and PaymentDetails for the initial
        // body come from the same query.
        var invoice = await dbContext.Invoices
            .Where(i => i.Id == @event.InvoiceId && i.BusinessId == @event.BusinessId)
            .Select(i => new { i.Status, i.ArchivedAt, i.PaymentDetails, i.Total, i.AmountPaid })
            .FirstOrDefaultAsync(cancellationToken);

        if (invoice is not null && (invoice.Status != InvoiceStatus.Overdue || invoice.ArchivedAt is not null))
        {
            _logger.LogInformation(
                "Invoice {InvoiceId} is no longer owed (status {Status}, archived at {ArchivedAt}); " +
                "no reminder recorded for event {EventId}.",
                @event.InvoiceId, invoice.Status, invoice.ArchivedAt, @event.EventId);
            return;
        }

        var (_, body) = InvoiceEmailContentBuilder.BuildOverdueReminder(
            @event.InvoiceNumber,
            @event.ClientName,
            invoice?.Total ?? @event.TotalAmount,
            @event.DueDate,
            invoice?.PaymentDetails,
            invoice?.AmountPaid ?? 0m);

        // A missing invoice is recorded as Failed with no NextAttemptAt, so it is never attempted.
        dbContext.Notifications.Add(new Notification
        {
            Id = Guid.NewGuid(),
            InvoiceId = @event.InvoiceId,
            NotificationType = NotificationType.OverdueReminder,
            Status = invoice is null ? NotificationStatus.Failed : NotificationStatus.Pending,
            Channel = "Email",
            Message = body,
            SourceEventId = @event.EventId,
            AttemptCount = 0,
            NextAttemptAt = invoice is null ? null : DateTime.UtcNow,
            LockedUntil = null
        });

        try
        {
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
        {
            SqlState: PostgresErrorCodes.UniqueViolation,
            ConstraintName: "IX_Notifications_SourceEventId"
        })
        {
            _logger.LogInformation("Notification for event {EventId} was recorded by another consumer.", @event.EventId);
        }
    }
}
