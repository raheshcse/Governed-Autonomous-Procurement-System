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

        builder.Property(a => a.ApproverUserId).HasMaxLength(36);
        builder.Property(a => a.ApproverRole).HasMaxLength(32);
        builder.Property(a => a.AuthorityDepartment).HasMaxLength(200);
        builder.Property(a => a.AuthorityCostCentre).HasMaxLength(64);
        builder.Property(a => a.GovernanceDecisionId).HasMaxLength(64);
        builder.Property(a => a.SignedPayload).HasMaxLength(4000);
        builder.Property(a => a.Signature).HasMaxLength(200);
        builder.Property(a => a.SigningKeyId).HasMaxLength(64);

        builder.HasIndex(a => new { a.OrderId, a.OrderVersion });
        // One decision that counts for each order version and level: the database itself refuses a second one.
        builder.HasIndex(a => new { a.OrderId, a.OrderVersion, a.Level })
            .IsUnique()
            .HasFilter("\"IsSuperseded\" = 0 AND \"ApproverUserId\" IS NOT NULL")
            .HasDatabaseName("IX_ApprovalRecords_OneCurrentDecision");

        // Approval history is protected: an order that has approval records cannot be deleted.
        builder.HasOne(a => a.Order)
            .WithMany(o => o.ApprovalRecords)
            .HasForeignKey(a => a.OrderId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(a => a.DemoRole)
            .WithMany()
            .HasForeignKey(a => a.DemoRoleId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
