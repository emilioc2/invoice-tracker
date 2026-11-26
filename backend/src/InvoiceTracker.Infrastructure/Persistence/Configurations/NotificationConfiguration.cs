using InvoiceTracker.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InvoiceTracker.Infrastructure.Persistence.Configurations;

public class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("Notifications");

        builder.HasKey(n => n.Id);

        builder.Property(n => n.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(20);

        builder.Property(n => n.NotificationType)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(20)
            // Existing rows (pre-dating this column) all came from the overdue pipeline — see the
            // AddNotificationType migration, which backfills them to this same default.
            .HasDefaultValue(InvoiceTracker.Domain.Enums.NotificationType.OverdueReminder);

        builder.Property(n => n.Channel)
            .IsRequired()
            .HasMaxLength(50);

        // Unbounded: an overdue reminder's body embeds free-text client name and payment details.
        builder.Property(n => n.Message)
            .IsRequired()
            .HasColumnType("text");

        builder.HasIndex(n => n.InvoiceId);

        // Supports OverdueReminderDispatcher's polling. Partial: finished and manually sent rows
        // have no NextAttemptAt, so the index only holds rows that still have work outstanding.
        builder.HasIndex(n => n.NextAttemptAt)
            .HasFilter("\"NextAttemptAt\" IS NOT NULL");

        // Used for Kafka idempotency — a SourceEventId is processed at most once.
        builder.HasIndex(n => n.SourceEventId)
            .IsUnique();
    }
}
