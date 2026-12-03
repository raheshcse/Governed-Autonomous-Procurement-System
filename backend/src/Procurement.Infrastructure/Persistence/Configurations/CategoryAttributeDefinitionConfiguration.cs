using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class CategoryAttributeDefinitionConfiguration : IEntityTypeConfiguration<CategoryAttributeDefinition>
{
    public void Configure(EntityTypeBuilder<CategoryAttributeDefinition> builder)
    {
        builder.ToTable("CategoryAttributeDefinitions");
        builder.HasKey(d => d.Id);

        builder.Property(d => d.Key).IsRequired().HasMaxLength(64);
        builder.Property(d => d.Label).IsRequired().HasMaxLength(100);
        builder.Property(d => d.DataType).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(d => d.IsRequired).IsRequired();
        builder.Property(d => d.AllowedValuesJson);

        // One attribute key per category.
        builder.HasIndex(d => new { d.CategoryId, d.Key }).IsUnique();

        // Attribute definitions belong to their category and are deleted with it.
        builder.HasOne(d => d.Category)
            .WithMany(c => c.AttributeDefinitions)
            .HasForeignKey(d => d.CategoryId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
