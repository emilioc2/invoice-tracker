using InvoiceTracker.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace InvoiceTracker.Infrastructure.Persistence.Configurations;

public class InvoiceConfiguration : IEntityTypeConfiguration<Invoice>
{
    public void Configure(EntityTypeBuilder<Invoice> builder)
    {
        builder.ToTable("Invoices");

        builder.HasKey(i => i.Id);

        // Optimistic concurrency (see architecture.md): Npgsql maps a uint row version to
        // PostgreSQL's xmin system column, so no data column exists for it. A shadow property keeps
        // the token out of the Domain entity.
        builder.Property<uint>("Version").IsRowVersion();

        builder.Property(i => i.InvoiceNumber)
            .IsRequired()
            .HasMaxLength(20);

        builder.Property(i => i.Status)
            .IsRequired()
            .HasConversion<string>()
            .HasMaxLength(20);

        builder.Property(i => i.Subtotal).HasColumnType("numeric(18,2)");
        builder.Property(i => i.TaxRate).HasColumnType("numeric(7,6)");
        builder.Property(i => i.TaxAmount).HasColumnType("numeric(18,2)");
        builder.Property(i => i.Total).HasColumnType("numeric(18,2)");
        builder.Property(i => i.AmountPaid).HasColumnType("numeric(18,2)").HasDefaultValue(0m);

        builder.Property(i => i.Notes).HasMaxLength(2000);
        builder.Property(i => i.PaymentDetails).HasMaxLength(2000);

        builder.Property(i => i.CreatedAtDate).IsRequired();
        builder.Property(i => i.DueDate).IsRequired();
        builder.Property(i => i.LastModifiedDate).IsRequired();

        builder.HasMany(i => i.LineItems)
            .WithOne(li => li.Invoice)
            .HasForeignKey(li => li.InvoiceId)
            .OnDelete(DeleteBehavior.Cascade);

        // Payments are never deleted, so nothing cascades to them.
        builder.HasMany(i => i.Payments)
            .WithOne()
            .HasForeignKey(p => p.InvoiceId)
            .OnDelete(DeleteBehavior.Restrict);

        // The overdue scanner's claim spans all businesses, so the BusinessId-led index below cannot
        // serve it.
        builder.HasIndex(i => i.DueDate)
            .HasFilter("\"Status\" IN ('Unpaid', 'PartiallyPaid') AND \"ArchivedAt\" IS NULL");

        // Hit by the filtered invoice list endpoint and the dashboard summary.
        builder.HasIndex(i => new { i.BusinessId, i.Status, i.DueDate });

        // Hit by list queries that filter active/archived invoices per business.
        builder.HasIndex(i => new { i.BusinessId, i.ArchivedAt });

        // Invoice numbers are unique per business, not globally.
        builder.HasIndex(i => new { i.BusinessId, i.InvoiceNumber })
            .IsUnique();
    }
}
