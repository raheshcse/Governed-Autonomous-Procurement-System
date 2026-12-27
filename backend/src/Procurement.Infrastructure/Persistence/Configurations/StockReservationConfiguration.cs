using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class StockReservationConfiguration : IEntityTypeConfiguration<StockReservation>
{
    public void Configure(EntityTypeBuilder<StockReservation> builder)
    {
        builder.ToTable("StockReservations", t =>
        {
            t.HasCheckConstraint("CK_StockReservations_Quantity_Positive", "\"Quantity\" >= 1");
        });
        builder.HasKey(r => r.Id);

        builder.Property(r => r.ProductId).IsRequired();
        builder.Property(r => r.SupplierId).IsRequired();
        builder.Property(r => r.Reference).IsRequired().HasMaxLength(60);
        builder.Property(r => r.Quantity).IsRequired();
        builder.Property(r => r.UnitOfMeasure).IsRequired().HasMaxLength(30);
        builder.Property(r => r.Status).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(r => r.ExpiresAtUtc);
        builder.Property(r => r.CreatedAtUtc).IsRequired();
        builder.Property(r => r.UpdatedAtUtc).IsRequired();

        // Reservation evidence must never vanish because a product or supplier is deleted: that would silently free held stock.
        builder.HasOne(r => r.Product)
            .WithMany()
            .HasForeignKey(r => r.ProductId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne<Supplier>()
            .WithMany()
            .HasForeignKey(r => r.SupplierId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasIndex(r => new { r.ProductId, r.Reference }).IsUnique();
        builder.HasIndex(r => new { r.ProductId, r.Status });
        builder.HasIndex(r => r.SupplierId);
    }
}
