using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class StockReservationCheckpointConfiguration : IEntityTypeConfiguration<StockReservationCheckpoint>
{
    public void Configure(EntityTypeBuilder<StockReservationCheckpoint> builder)
    {
        builder.ToTable("StockReservationCheckpoints");
        builder.HasKey(c => c.Id);

        builder.Property(c => c.ProductId).IsRequired();
        builder.Property(c => c.VerifiedAtUtc).IsRequired();
        builder.Property(c => c.Source).IsRequired().HasMaxLength(200);
        builder.Property(c => c.UpdatedAtUtc).IsRequired();

        builder.HasOne(c => c.Product)
            .WithMany()
            .HasForeignKey(c => c.ProductId)
            .OnDelete(DeleteBehavior.Restrict);

        // One checkpoint per product.
        builder.HasIndex(c => c.ProductId).IsUnique();
    }
}
