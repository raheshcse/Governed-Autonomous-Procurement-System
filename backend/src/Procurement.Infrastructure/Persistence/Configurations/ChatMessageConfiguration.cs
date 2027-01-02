using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class ChatMessageConfiguration : IEntityTypeConfiguration<ChatMessage>
{
    public void Configure(EntityTypeBuilder<ChatMessage> builder)
    {
        builder.ToTable("ChatMessages");
        builder.HasKey(m => m.Id);

        builder.Property(m => m.ConversationId).IsRequired().HasMaxLength(64);
        builder.Property(m => m.Role).IsRequired().HasConversion<string>().HasMaxLength(30);
        builder.Property(m => m.Content).IsRequired();
        builder.Property(m => m.CreatedAtUtc).IsRequired();
        builder.Property(m => m.ClientMessageId).HasMaxLength(64);
        builder.Property(m => m.CostCentreCode).HasMaxLength(64);

        builder.HasIndex(m => new { m.ConversationId, m.CreatedAtUtc });
        builder.HasIndex(m => new { m.ConversationId, m.ClientMessageId, m.Role }).IsUnique();

        builder.HasOne(m => m.Conversation)
            .WithMany(c => c.Messages)
            .HasForeignKey(m => m.ConversationId)
            .OnDelete(DeleteBehavior.Cascade);

        // Chat history is not audit evidence: if an order is ever removed, the message stays but loses its link.
        builder.HasOne(m => m.Order)
            .WithMany()
            .HasForeignKey(m => m.OrderId)
            .IsRequired(false)
            .OnDelete(DeleteBehavior.SetNull);
    }
}
