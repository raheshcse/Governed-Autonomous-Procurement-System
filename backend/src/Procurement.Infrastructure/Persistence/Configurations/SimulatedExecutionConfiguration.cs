using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class SimulatedExecutionConfiguration : IEntityTypeConfiguration<SimulatedExecution>
{
    public void Configure(EntityTypeBuilder<SimulatedExecution> builder)
    {
        builder.ToTable("SimulatedExecutions", t =>
        {
            t.HasCheckConstraint("CK_SimulatedExecutions_OrderVersion_AtLeastOne", "\"OrderVersion\" >= 1");
        });
        builder.HasKey(e => e.Id);

        builder.Property(e => e.OrderVersion).IsRequired();
        builder.Property(e => e.SimulationReference).IsRequired().HasMaxLength(100);
        builder.Property(e => e.ExecutedAtUtc).IsRequired();

        // The unique index on OrderId is the database-level guard against executing an order twice.
        builder.HasIndex(e => e.OrderId).IsUnique();

        builder.HasOne(e => e.Order)
            .WithOne(o => o.SimulatedExecution)
            .HasForeignKey<SimulatedExecution>(e => e.OrderId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
