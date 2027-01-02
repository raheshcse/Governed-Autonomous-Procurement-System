using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class OrderConfiguration : IEntityTypeConfiguration<Order>
{
    public void Configure(EntityTypeBuilder<Order> builder)
    {
        builder.ToTable("Orders", t =>
        {
            t.HasCheckConstraint("CK_Orders_Version_AtLeastOne", "\"Version\" >= 1");
            t.HasCheckConstraint("CK_Orders_TotalCents_NonNegative", "\"TotalCents\" >= 0");
            t.HasCheckConstraint("CK_Orders_GovernanceGeneration_NonNegative", "\"GovernanceGeneration\" >= 0");
            t.HasCheckConstraint(
                "CK_Orders_RequiredApprovalLevel_AtLeastOne",
                "\"RequiredApprovalLevel\" IS NULL OR \"RequiredApprovalLevel\" >= 1");
        });
        builder.HasKey(o => o.Id);

        builder.Property(o => o.OrderNumber).IsRequired().HasMaxLength(40);
        builder.Property(o => o.Status).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(o => o.Version).IsRequired();
        builder.Property(o => o.ContentHash).IsRequired().HasMaxLength(64);
        builder.Property(o => o.TotalCents).IsRequired();
        builder.Property(o => o.CreatedByType).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(o => o.GovernanceGeneration).IsRequired();
        builder.Property(o => o.Purpose).IsRequired().HasMaxLength(500);
        builder.Property(o => o.ContextJson);
        builder.Property(o => o.CreatedAtUtc).IsRequired();
        builder.Property(o => o.UpdatedAtUtc).IsRequired();

        builder.Property(o => o.RequesterUserId).HasMaxLength(36);
        builder.Property(o => o.RecommendationId).HasMaxLength(64);
        builder.Property(o => o.Department).IsRequired().HasMaxLength(200);
        builder.Property(o => o.CostCentreCode).IsRequired().HasMaxLength(64);
        builder.Property(o => o.CategoryName).IsRequired().HasMaxLength(200);
        builder.Property(o => o.IndustryCode).IsRequired().HasMaxLength(64);
        builder.Property(o => o.ItemDescription).IsRequired().HasMaxLength(500);
        builder.Property(o => o.SupplierName).IsRequired().HasMaxLength(200);
        builder.Property(o => o.Currency).IsRequired().HasMaxLength(3);
        builder.Property(o => o.LatestDecisionId).HasMaxLength(64);
        builder.Property(o => o.Revision).IsRequired().IsConcurrencyToken();

        builder.HasIndex(o => o.OrderNumber).IsUnique();
        // One recommendation can become one order, so a repeated submission cannot make a second one.
        builder.HasIndex(o => o.RecommendationId).IsUnique();
        builder.HasIndex(o => o.RequesterUserId);
        builder.HasIndex(o => new { o.Department, o.CostCentreCode });
        builder.HasIndex(o => o.Status);
    }
}
