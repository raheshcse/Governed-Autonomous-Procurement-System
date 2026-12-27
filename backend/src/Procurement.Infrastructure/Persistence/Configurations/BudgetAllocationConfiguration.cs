using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class BudgetAllocationConfiguration : IEntityTypeConfiguration<BudgetAllocation>
{
    public void Configure(EntityTypeBuilder<BudgetAllocation> builder)
    {
        builder.ToTable("BudgetAllocations", t =>
        {
            t.HasCheckConstraint("CK_BudgetAllocations_AllocatedCents_NonNegative", "\"AllocatedCents\" >= 0");
            t.HasCheckConstraint("CK_BudgetAllocations_Period_EndNotBeforeStart", "\"PeriodEnd\" >= \"PeriodStart\"");
        });
        builder.HasKey(a => a.Id);

        builder.Property(a => a.Department).IsRequired().HasMaxLength(200);

        // NOCASE: "mfg-001" and "MFG-001" are the same cost centre, in lookups and in the unique index.
        builder.Property(a => a.CostCentreCode).IsRequired().HasMaxLength(40).UseCollation("NOCASE");
        builder.Property(a => a.AllocatedCents).IsRequired();
        builder.Property(a => a.Currency).IsRequired().HasMaxLength(3);
        builder.Property(a => a.PeriodStart).IsRequired();
        builder.Property(a => a.PeriodEnd).IsRequired();
        builder.Property(a => a.IsActive).IsRequired();
        builder.Property(a => a.CommitmentsVerifiedAtUtc);
        builder.Property(a => a.CreatedAtUtc).IsRequired();
        builder.Property(a => a.UpdatedAtUtc).IsRequired();

        // One active allocation per cost centre and period start. (Overlapping periods are rejected by the provider as ambiguous.)
        builder.HasIndex(a => new { a.CostCentreCode, a.PeriodStart })
            .IsUnique()
            .HasFilter("\"IsActive\" = 1");
        builder.HasIndex(a => a.Department);
    }
}
