using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence.Configurations;

public class RecommendationConfiguration : IEntityTypeConfiguration<Recommendation>
{
    public void Configure(EntityTypeBuilder<Recommendation> builder)
    {
        builder.ToTable("Recommendations");
        builder.HasKey(r => r.Id);
        builder.Property(r => r.Id).HasMaxLength(64);
        builder.Property(r => r.RequesterUserId).IsRequired().HasMaxLength(36);
        builder.Property(r => r.AgentId).IsRequired().HasMaxLength(128);
        builder.Property(r => r.ProposalJson).IsRequired();
        builder.Property(r => r.ProposalHash).IsRequired().HasMaxLength(64);
        builder.Property(r => r.Deadline).HasMaxLength(200);
        builder.HasIndex(r => new { r.RequesterUserId, r.CreatedAtUtc });
    }
}
