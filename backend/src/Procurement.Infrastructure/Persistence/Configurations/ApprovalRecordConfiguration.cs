using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class ApprovalRecordConfiguration : IEntityTypeConfiguration<ApprovalRecord>
{
    public void Configure(EntityTypeBuilder<ApprovalRecord> builder)
    {
        builder.ToTable("ApprovalRecords", t =>
        {
            t.HasCheckConstraint("CK_ApprovalRecords_OrderVersion_AtLeastOne", "\"OrderVersion\" >= 1");
            t.HasCheckConstraint("CK_ApprovalRecords_Level_AtLeastOne", "\"Level\" >= 1");
        });
        builder.HasKey(a => a.Id);

        builder.Property(a => a.OrderVersion).IsRequired();
        builder.Property(a => a.ContentHash).IsRequired().HasMaxLength(64);
        builder.Property(a => a.Level).IsRequired();
        builder.Property(a => a.Decision).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(a => a.Comment).HasMaxLength(1000);
        builder.Property(a => a.DecidedAtUtc).IsRequired();
        builder.Property(a => a.IsSuperseded).IsRequired();
        builder.Property(a => a.LedgerEntryId).HasMaxLength(64);

        builder.HasIndex(a => new { a.OrderId, a.OrderVersion });

        // Approval history is protected: an order that has approval records cannot be deleted.
        builder.HasOne(a => a.Order)
            .WithMany(o => o.ApprovalRecords)
            .HasForeignKey(a => a.OrderId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(a => a.DemoRole)
            .WithMany()
            .HasForeignKey(a => a.DemoRoleId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
