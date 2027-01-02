using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public sealed class AssistantConversationConfiguration : IEntityTypeConfiguration<AssistantConversation>
{
    public void Configure(EntityTypeBuilder<AssistantConversation> builder)
    {
        builder.ToTable("AssistantConversations");
        builder.HasKey(c => c.Id);

        builder.Property(c => c.Id).HasMaxLength(64);
        builder.Property(c => c.OwnerUserId).IsRequired().HasMaxLength(36);
        builder.Property(c => c.Title).IsRequired().HasMaxLength(120);
        builder.Property(c => c.IndustryCode).HasMaxLength(64);
        builder.Property(c => c.CreatedAtUtc).IsRequired();
        builder.Property(c => c.LastUpdatedAtUtc).IsRequired();

        builder.HasIndex(c => new { c.OwnerUserId, c.LastUpdatedAtUtc, c.Id });
    }
}
