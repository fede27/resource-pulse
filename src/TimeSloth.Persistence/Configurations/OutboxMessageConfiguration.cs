using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using TimeSloth.Persistence.Outbox;
using TimeSloth.Persistence.Tenancy;

namespace TimeSloth.Persistence.Configurations;

public sealed class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("outbox_messages");
        builder.HasKey(m => m.Id);
        builder.Property(m => m.Id).ValueGeneratedNever();
        builder.HasTenantId();

        builder.Property(m => m.Type).HasMaxLength(100).IsRequired();
        builder.Property(m => m.Payload).HasColumnType("jsonb").IsRequired();
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(m => m.Attempts).IsConcurrencyToken();
        builder.Property(m => m.LastError).HasMaxLength(500);

        // What the reader asks every few seconds, and almost always finds empty.
        builder.HasIndex(TenantModel.TenantIdProperty, nameof(OutboxMessage.NextAttemptAt))
            .HasFilter("status = 'Pending'")
            .HasDatabaseName("ix_outbox_messages_due");
    }
}
