using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class SupplierConfiguration : IEntityTypeConfiguration<Supplier>
{
    public void Configure(EntityTypeBuilder<Supplier> builder)
    {
        builder.ToTable("Suppliers");
        builder.HasKey(s => s.Id);

        builder.Property(s => s.Name).IsRequired().HasMaxLength(200);
        builder.Property(s => s.ComplianceStatus).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(s => s.CreatedAtUtc).IsRequired();

        builder.HasIndex(s => s.Name).IsUnique();
    }
}
