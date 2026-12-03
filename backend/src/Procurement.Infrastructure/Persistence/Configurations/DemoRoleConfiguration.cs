using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class DemoRoleConfiguration : IEntityTypeConfiguration<DemoRole>
{
    public void Configure(EntityTypeBuilder<DemoRole> builder)
    {
        builder.ToTable("DemoRoles", t =>
        {
            t.HasCheckConstraint(
                "CK_DemoRoles_MaxApprovalCents_NonNegative",
                "\"MaxApprovalCents\" IS NULL OR \"MaxApprovalCents\" >= 0");
        });
        builder.HasKey(r => r.Id);

        builder.Property(r => r.Name).IsRequired().HasMaxLength(100);
        builder.Property(r => r.Kind).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(r => r.Rank);
        builder.Property(r => r.MaxApprovalCents);

        builder.HasIndex(r => r.Name).IsUnique();
    }
}
