using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Procurement.Core.Audit;

namespace Procurement.Infrastructure.GovernanceAudit;

/// <summary>
/// The governance decision register's OWN database context. It uses its own SQLite file (never the procurement database), so an audit save can never
/// hold a lock that another request's evidence reads need (Phase 1B R2, Section 3, finding H1). It has its own migrations in the Migrations/Audit folder.
/// </summary>
public sealed class GovernanceAuditDbContext : DbContext
{
    public GovernanceAuditDbContext(DbContextOptions<GovernanceAuditDbContext> options) : base(options)
    {
    }

    public DbSet<GovernanceDecisionRecord> GovernanceDecisionRecords => Set<GovernanceDecisionRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<GovernanceDecisionRecord>(b =>
        {
            b.ToTable("GovernanceDecisionRecords");
            b.HasKey(r => r.Id);
            b.Property(r => r.Id).ValueGeneratedOnAdd();
            b.Property(r => r.GovernanceDecisionId).IsRequired().HasMaxLength(64);
            b.HasIndex(r => r.GovernanceDecisionId).IsUnique();
            b.Property(r => r.RunId).HasMaxLength(64);
            b.Property(r => r.RecordKind).IsRequired().HasConversion<string>().HasMaxLength(32);
            b.Property(r => r.GovernanceOutcome).HasMaxLength(32);
            b.Property(r => r.SealedProposalHash).HasMaxLength(64);
            b.Property(r => r.SpecificationName).HasMaxLength(128);
            b.Property(r => r.SpecificationVersion).HasMaxLength(64);
            b.Property(r => r.PolicyConfigurationHash).HasMaxLength(64);
            b.Property(r => r.InitialPersistenceStatus).HasConversion<string>().HasMaxLength(32);
            b.Property(r => r.LatestPersistenceStatus).IsRequired().HasConversion<string>().HasMaxLength(32);
            b.Property(r => r.LastReasonCode).HasMaxLength(64);
            b.Property(r => r.ReconciliationStatus).IsRequired().HasConversion<string>().HasMaxLength(32);
            b.Property(r => r.ConfirmedCheckpointReference).HasMaxLength(128);
            b.Property(r => r.PreparedRecordsHash).HasMaxLength(64);
        });
    }
}

/// <summary>Used only by the EF command-line tools. Always pass <c>--context GovernanceAuditDbContext</c>, because the solution now has two contexts.</summary>
public sealed class GovernanceAuditDbContextFactory : IDesignTimeDbContextFactory<GovernanceAuditDbContext>
{
    public GovernanceAuditDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<GovernanceAuditDbContext>()
            .UseSqlite(GovernanceAuditDatabaseLocation.DesignTimeConnectionString())
            .Options;
        return new GovernanceAuditDbContext(options);
    }
}
