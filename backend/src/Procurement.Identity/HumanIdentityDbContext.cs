using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Procurement.Identity;

/// <summary>
/// The accounts' OWN database context and SQLite file, like the governance register. The agent's catalogue queries and governance's evidence queries run on the procurement database and
/// can therefore never reach a password hash or a session.
/// </summary>
public sealed class HumanIdentityDbContext(DbContextOptions<HumanIdentityDbContext> options) : IdentityUserContext<HumanUser>(options)
{
    public DbSet<RecoveryCode> RecoveryCodes => Set<RecoveryCode>();

    public DbSet<UserSession> Sessions => Set<UserSession>();

    public DbSet<AccessGrant> AccessGrants => Set<AccessGrant>();

    public DbSet<SecurityEvent> SecurityEvents => Set<SecurityEvent>();

    public DbSet<SignInThrottle> SignInThrottles => Set<SignInThrottle>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        KeepEvents();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        KeepEvents();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>The application can only add security events. (Somebody with access to the file can still change it; the file is not a tamper-evident ledger.)</summary>
    private void KeepEvents()
    {
        if (ChangeTracker.Entries<SecurityEvent>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
        {
            throw new InvalidOperationException("Security events can only be added.");
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) => configurationBuilder.Properties<DateTime>().HaveConversion<UtcConverter>();

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder); // the standard Identity tables: users (no role tables), claims, logins (for a later OpenID Connect sign-in) and tokens
        modelBuilder.Entity<HumanUser>(b =>
        {
            b.ToTable("AspNetUsers", t => t.HasCheckConstraint("CK_Users_Role", "\"Role\" IS NULL OR \"Role\" IN ('Administrator','Requester','Approver','Auditor')"));
            b.Property(u => u.Email).IsRequired();
            b.Property(u => u.NormalizedEmail).IsRequired();
            b.HasIndex(u => u.NormalizedEmail).HasDatabaseName("EmailIndex").IsUnique();
            b.Property(u => u.Role).HasMaxLength(32);
            b.Property(u => u.UsedCodeHashes).HasMaxLength(700);
        });
        modelBuilder.Entity<SignInThrottle>(b =>
        {
            b.ToTable("SignInThrottles");
            b.Property(t => t.AccountKey).IsRequired().HasMaxLength(64);
            b.Property(t => t.Source).IsRequired().HasMaxLength(80);
            b.HasIndex(t => new { t.AccountKey, t.Source }).IsUnique();
        });
        modelBuilder.Entity<RecoveryCode>(b =>
        {
            b.ToTable("RecoveryCodes");
            b.Property(c => c.UserId).IsRequired().HasMaxLength(36);
            b.Property(c => c.CodeHash).IsRequired().HasMaxLength(64);
            b.HasIndex(c => new { c.UserId, c.CodeHash }).IsUnique();
            b.HasOne<HumanUser>().WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<UserSession>(b =>
        {
            b.ToTable("Sessions");
            b.Property(s => s.TokenHash).IsRequired().HasMaxLength(64);
            b.HasIndex(s => s.TokenHash).IsUnique();
            b.Property(s => s.UserId).IsRequired().HasMaxLength(36);
            b.Property(s => s.Stage).HasConversion<string>().HasMaxLength(32);
            b.Property(s => s.SecurityStamp).IsRequired().HasMaxLength(64);
            b.HasOne<HumanUser>().WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<AccessGrant>(b =>
        {
            b.ToTable("AccessGrants", t => t.HasCheckConstraint("CK_AccessGrants_Limit", "(\"Role\" = 'Approver' AND \"MaxTransactionCents\" > 0) OR (\"Role\" IN ('Requester','Auditor') AND \"MaxTransactionCents\" IS NULL)"));
            b.Property(g => g.UserId).IsRequired().HasMaxLength(36);
            b.Property(g => g.Role).IsRequired().HasMaxLength(32);
            b.Property(g => g.Department).IsRequired().HasMaxLength(200);
            b.Property(g => g.CostCentreCode).IsRequired().HasMaxLength(64);
            b.HasIndex(g => new { g.UserId, g.Role, g.Department, g.CostCentreCode }).IsUnique();
            b.HasOne<HumanUser>().WithMany().HasForeignKey(g => g.UserId).OnDelete(DeleteBehavior.Restrict);
        });
        modelBuilder.Entity<SecurityEvent>(b =>
        {
            b.ToTable("SecurityEvents");
            b.Property(e => e.Type).IsRequired().HasMaxLength(64);
            b.Property(e => e.UserId).HasMaxLength(36);
            b.Property(e => e.ActorId).HasMaxLength(128);
            b.Property(e => e.Detail).HasMaxLength(300);
            b.Property(e => e.RemoteAddress).HasMaxLength(64);
            b.HasIndex(e => e.UserId);
        });
    }
}

/// <summary>Used only by the EF command-line tools: <c>--project src\Procurement.Identity --startup-project src\Procurement.Api --context HumanIdentityDbContext</c>.</summary>
public sealed class HumanIdentityDbContextFactory : IDesignTimeDbContextFactory<HumanIdentityDbContext>
{
    public HumanIdentityDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<HumanIdentityDbContext>().UseSqlite(IdentityDatabaseLocation.Resolve(null, null)).Options);
}
