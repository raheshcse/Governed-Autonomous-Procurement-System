using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class OrderLineConfiguration : IEntityTypeConfiguration<OrderLine>
{
    public void Configure(EntityTypeBuilder<OrderLine> builder)
    {
        builder.ToTable("OrderLines", t =>
        {
            t.HasCheckConstraint("CK_OrderLines_Quantity_Positive", "\"Quantity\" > 0");
            t.HasCheckConstraint("CK_OrderLines_UnitPriceCentsSnapshot_NonNegative", "\"UnitPriceCentsSnapshot\" >= 0");
            t.HasCheckConstraint("CK_OrderLines_LineTotalCents_NonNegative", "\"LineTotalCents\" >= 0");
        });
        builder.HasKey(l => l.Id);

        builder.Property(l => l.Quantity).IsRequired();
        builder.Property(l => l.UnitPriceCentsSnapshot).IsRequired();
        builder.Property(l => l.LineTotalCents).IsRequired();

        // A product can appear only once per order (change the quantity instead).
        builder.HasIndex(l => new { l.OrderId, l.ProductId }).IsUnique();

        // Lines belong to their order and are deleted with it.
        builder.HasOne(l => l.Order)
            .WithMany(o => o.Lines)
            .HasForeignKey(l => l.OrderId)
            .OnDelete(DeleteBehavior.Cascade);

        // A product cannot be deleted while an order line uses it.
        builder.HasOne(l => l.Product)
            .WithMany()
            .HasForeignKey(l => l.ProductId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}
