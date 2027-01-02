using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class AuditEventConfiguration : IEntityTypeConfiguration<AuditEvent>
{
    public void Configure(EntityTypeBuilder<AuditEvent> builder)
    {
        builder.ToTable("AuditEvents");
        builder.HasKey(a => a.Id);

        builder.Property(a => a.OccurredAtUtc).IsRequired();
        builder.Property(a => a.ActorType).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(a => a.ActorRole).HasMaxLength(100);
        builder.Property(a => a.EventType).IsRequired().HasMaxLength(100);
        builder.Property(a => a.Summary).IsRequired().HasMaxLength(500);
        builder.Property(a => a.DetailsJson);
        builder.Property(a => a.DecisionId).HasMaxLength(200);
        builder.Property(a => a.LedgerEntryId).HasMaxLength(64);

        builder.Property(a => a.EventId).HasMaxLength(64);
        builder.Property(a => a.ActorId).HasMaxLength(128);
        builder.Property(a => a.CorrelationId).HasMaxLength(64);
        builder.Property(a => a.Category).HasMaxLength(40);
        builder.Property(a => a.Outcome).HasMaxLength(40);
        builder.Property(a => a.ReasonCode).HasMaxLength(64);
        builder.Property(a => a.SnapshotHash).HasMaxLength(64);

        builder.HasIndex(a => a.EventId).IsUnique();
        builder.HasIndex(a => a.OrderId);
        builder.HasIndex(a => a.OccurredAtUtc);

        // The audit trail is protected: an order that has audit events cannot be deleted.
        builder.HasOne(a => a.Order)
            .WithMany()
            .HasForeignKey(a => a.OrderId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
