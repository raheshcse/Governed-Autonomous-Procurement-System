using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class BudgetCommitmentConfiguration : IEntityTypeConfiguration<BudgetCommitment>
{
    public void Configure(EntityTypeBuilder<BudgetCommitment> builder)
    {
        builder.ToTable("BudgetCommitments", t =>
        {
            t.HasCheckConstraint("CK_BudgetCommitments_AmountCents_NonNegative", "\"AmountCents\" >= 0");
        });
        builder.HasKey(c => c.Id);

        builder.Property(c => c.AllocationId).IsRequired();
        builder.Property(c => c.Reference).IsRequired().HasMaxLength(60);
        builder.Property(c => c.AmountCents).IsRequired();
        builder.Property(c => c.Currency).IsRequired().HasMaxLength(3);
        builder.Property(c => c.Status).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(c => c.OrderId);
        builder.Property(c => c.CreatedAtUtc).IsRequired();
        builder.Property(c => c.UpdatedAtUtc).IsRequired();

        // A commitment never disappears just because its allocation is deleted: that would silently free committed money.
        builder.HasOne(c => c.Allocation)
            .WithMany(a => a.Commitments)
            .HasForeignKey(c => c.AllocationId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Order>()
            .WithMany()
            .HasForeignKey(c => c.OrderId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(c => new { c.AllocationId, c.Reference }).IsUnique();
        builder.HasIndex(c => new { c.AllocationId, c.Status });
        builder.HasIndex(c => c.OrderId);
    }
}
