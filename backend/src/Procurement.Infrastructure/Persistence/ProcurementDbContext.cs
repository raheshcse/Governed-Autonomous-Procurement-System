using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;

namespace Procurement.Infrastructure.Persistence;

/// <summary>
/// The EF Core "session" with the database. Each DbSet below becomes one table.
/// How each entity maps to its table is described in the classes under Persistence/Configurations.
/// </summary>
public class ProcurementDbContext : DbContext
{
    public ProcurementDbContext(DbContextOptions<ProcurementDbContext> options)
        : base(options)
    {
    }

    public DbSet<Supplier> Suppliers => Set<Supplier>();
    public DbSet<ProductCategory> ProductCategories => Set<ProductCategory>();
    public DbSet<CategoryAttributeDefinition> CategoryAttributeDefinitions => Set<CategoryAttributeDefinition>();
    public DbSet<Product> Products => Set<Product>();
    public DbSet<Recommendation> Recommendations => Set<Recommendation>();
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OrderLine> OrderLines => Set<OrderLine>();
    public DbSet<DemoRole> DemoRoles => Set<DemoRole>();
    public DbSet<ApprovalRecord> ApprovalRecords => Set<ApprovalRecord>();
    public DbSet<AuditEvent> AuditEvents => Set<AuditEvent>();
    public DbSet<SimulatedExecution> SimulatedExecutions => Set<SimulatedExecution>();
    public DbSet<AssistantConversation> AssistantConversations => Set<AssistantConversation>();
    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();
    public DbSet<BudgetAllocation> BudgetAllocations => Set<BudgetAllocation>();
    public DbSet<BudgetCommitment> BudgetCommitments => Set<BudgetCommitment>();
    public DbSet<StockReservation> StockReservations => Set<StockReservation>();
    public DbSet<StockReservationCheckpoint> StockReservationCheckpoints => Set<StockReservationCheckpoint>();

    public override int SaveChanges(bool acceptAllChangesOnSuccess)
    {
        KeepHistory();
        return base.SaveChanges(acceptAllChangesOnSuccess);
    }

    public override Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        KeepHistory();
        return base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
    }

    /// <summary>
    /// History is added, not rewritten: an audit event is never changed or deleted through the application, and a recorded decision can only be marked as no longer counting.
    /// This stops mistakes in the application. It does not stop somebody who edits the database file; the order evidence ledger and the signatures are there to show that.
    /// </summary>
    private void KeepHistory()
    {
        if (ChangeTracker.Entries<AuditEvent>().Any(e => e.State is EntityState.Modified or EntityState.Deleted))
        {
            throw new InvalidOperationException("Audit events can only be added.");
        }

        if (ChangeTracker.Entries<ApprovalRecord>().Any(e => e.State == EntityState.Deleted
            || (e.State == EntityState.Modified && e.Properties.Any(p => p.IsModified && p.Metadata.Name != nameof(ApprovalRecord.IsSuperseded)))))
        {
            throw new InvalidOperationException("A recorded approval decision cannot be changed or deleted.");
        }
    }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        // Finds every IEntityTypeConfiguration<T> class in this project and applies it.
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(ProcurementDbContext).Assembly);
    }
}
