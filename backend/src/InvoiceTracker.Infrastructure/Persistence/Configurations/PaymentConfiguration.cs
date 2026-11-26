using InvoiceTracker.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InvoiceTracker.Infrastructure.Persistence.Configurations;

public class PaymentConfiguration : IEntityTypeConfiguration<Payment>
{
    public void Configure(EntityTypeBuilder<Payment> builder)
    {
        builder.ToTable("Payments");

        builder.HasKey(p => p.Id);

        builder.Property(p => p.Amount).HasColumnType("numeric(18,2)");
        builder.Property(p => p.PaidAt).HasColumnType("date");
        builder.Property(p => p.Method).HasMaxLength(50);
        builder.Property(p => p.Reference).HasMaxLength(200);
        builder.Property(p => p.VoidReason).HasMaxLength(500);

        builder.HasIndex(p => p.InvoiceId);

        // Backs the idempotency check against two concurrent requests carrying the same key.
        builder.HasIndex(p => new { p.InvoiceId, p.IdempotencyKey })
            .IsUnique();
    }
}
