using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using static Procurement.Infrastructure.Tests.Budget.BudgetTestData;

namespace Procurement.Infrastructure.Tests.Budget;

/// <summary>Checks the real migration: tables, money columns, constraints, indexes, foreign keys, and that existing data is untouched.</summary>
public class BudgetSchemaTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private static List<string> Column(Procurement.Infrastructure.Persistence.ProcurementDbContext context, string sql)
    {
        var values = new List<string>();
        var connection = context.Database.GetDbConnection();
        connection.Open();
        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                values.Add(reader.GetString(0));
            }
        }
        finally
        {
            connection.Close();
        }

        return values;
    }

    [Fact]
    public void Migration_creates_the_budget_tables_and_keeps_the_existing_ones()
    {
        using var context = _db.CreateContext();
        var tables = Column(context, "SELECT name FROM sqlite_master WHERE type = 'table'");

        foreach (var expected in new[] { "BudgetAllocations", "BudgetCommitments", "Suppliers", "Products", "Orders", "OrderLines", "AuditEvents" })
        {
            Assert.Contains(expected, tables);
        }
    }

    [Fact]
    public void The_budget_migration_follows_the_initial_migration()
    {
        using var context = _db.CreateContext();
        var applied = context.Database.GetAppliedMigrations().ToList();

        // Later phases add more migrations after these two (the exact full list is asserted in StockSchemaTests), so only the order of these two is fixed here.
        Assert.True(applied.Count >= 2);
        Assert.EndsWith("_InitialCreate", applied[0]);
        Assert.EndsWith("_AddBudgetEvidence", applied[1]);
        Assert.Empty(context.Database.GetPendingMigrations());
    }

    [Fact]
    public void Money_columns_are_integer_columns()
    {
        using var context = _db.CreateContext();
        var allocationTypes = Column(context, "SELECT name || ':' || type FROM pragma_table_info('BudgetAllocations')");
        var commitmentTypes = Column(context, "SELECT name || ':' || type FROM pragma_table_info('BudgetCommitments')");

        Assert.Contains("AllocatedCents:INTEGER", allocationTypes);
        Assert.Contains("AmountCents:INTEGER", commitmentTypes);
    }

    [Fact]
    public void Expected_indexes_exist()
    {
        using var context = _db.CreateContext();
        var indexes = Column(context, "SELECT name FROM sqlite_master WHERE type = 'index'");

        foreach (var expected in new[]
        {
            "IX_BudgetAllocations_CostCentreCode_PeriodStart", "IX_BudgetAllocations_Department",
            "IX_BudgetCommitments_AllocationId_Reference", "IX_BudgetCommitments_AllocationId_Status", "IX_BudgetCommitments_OrderId",
        })
        {
            Assert.Contains(expected, indexes);
        }
    }

    [Fact]
    public async Task Negative_allocation_is_rejected_by_the_database()
    {
        await using var context = _db.CreateContext();
        await Assert.ThrowsAsync<DbUpdateException>(() => AddAllocationAsync(context, allocatedCents: -1));
    }

    [Fact]
    public async Task Period_that_ends_before_it_starts_is_rejected_by_the_database()
    {
        await using var context = _db.CreateContext();
        await Assert.ThrowsAsync<DbUpdateException>(() => AddAllocationAsync(context, start: new DateOnly(2027, 1, 1), end: new DateOnly(2026, 1, 1)));
    }

    [Fact]
    public async Task Negative_commitment_is_rejected_by_the_database()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await Assert.ThrowsAsync<DbUpdateException>(() => AddCommitmentAsync(context, id, "PO-1", -5));
    }

    [Fact]
    public async Task Two_active_allocations_with_the_same_cost_centre_and_start_are_rejected_even_with_different_case()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, "MFG-001");
        await Assert.ThrowsAsync<DbUpdateException>(() => AddAllocationAsync(context, "mfg-001"));
    }

    [Fact]
    public async Task An_inactive_allocation_may_repeat_the_cost_centre_and_start()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, "MFG-001");
        await AddAllocationAsync(context, "MFG-001", isActive: false);

        Assert.Equal(2, await context.BudgetAllocations.CountAsync());
    }

    [Fact]
    public async Task Commitment_reference_is_unique_within_an_allocation_but_can_repeat_across_allocations()
    {
        await using var context = _db.CreateContext();
        var a = await AddAllocationAsync(context, "MFG-001");
        var b = await AddAllocationAsync(context, "MNT-001");
        await AddCommitmentAsync(context, a, "PO-1", 1);
        await AddCommitmentAsync(context, b, "PO-1", 1);

        await Assert.ThrowsAsync<DbUpdateException>(() => AddCommitmentAsync(context, a, "PO-1", 2));
    }

    [Fact]
    public async Task Commitment_must_belong_to_an_existing_allocation()
    {
        await using var context = _db.CreateContext();
        await Assert.ThrowsAsync<DbUpdateException>(() => AddCommitmentAsync(context, 9999, "PO-1", 1));
    }

    [Fact]
    public async Task Deleting_an_allocation_that_has_commitments_is_refused()
    {
        // Arrange with one context.
        await using (var arrange = _db.CreateContext())
        {
            var id = await AddAllocationAsync(arrange);
            await AddCommitmentAsync(arrange, id, "PO-1", 1);
        }

        // Act with a fresh context that loads ONLY the allocation. The change tracker therefore does not know about the
        // commitment, so EF Core cannot reject the delete itself and the SQL DELETE reaches SQLite, which must enforce the
        // RESTRICT foreign key. (If the commitment were tracked, EF would throw InvalidOperationException about a severed
        // required relationship before any SQL ran, and that would not test the database.)
        await using (var act = _db.CreateContext())
        {
            var allocation = await act.BudgetAllocations.SingleAsync();
            act.BudgetAllocations.Remove(allocation);

            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => act.SaveChangesAsync());
            Assert.IsType<Microsoft.Data.Sqlite.SqliteException>(failure.InnerException);
        }

        // Assert with another fresh context: nothing was deleted.
        await using var assert = _db.CreateContext();
        Assert.Equal(1, await assert.BudgetAllocations.CountAsync());
        Assert.Equal(1, await assert.BudgetCommitments.CountAsync());
    }

    [Fact]
    public async Task Commitment_can_point_to_an_existing_order_and_not_to_a_missing_one()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        context.Orders.Add(new Order { OrderNumber = "PO-000001", Purpose = "test", ContentHash = new string('a', 64) });
        await context.SaveChangesAsync();
        var orderId = await context.Orders.Select(o => o.Id).SingleAsync();

        context.BudgetCommitments.Add(new BudgetCommitment { AllocationId = id, Reference = "PO-000001", AmountCents = 1, OrderId = orderId });
        await context.SaveChangesAsync();

        context.BudgetCommitments.Add(new BudgetCommitment { AllocationId = id, Reference = "PO-X", AmountCents = 1, OrderId = 424242 });
        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }

    [Fact]
    public async Task Status_is_stored_as_readable_text()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", 1, BudgetCommitmentStatus.Released);

        var stored = Column(context, "SELECT Status FROM BudgetCommitments");

        Assert.Equal(new[] { "Released" }, stored);
    }

    [Fact]
    public void Applying_the_migration_again_changes_nothing()
    {
        using var context = _db.CreateContext();
        context.Database.Migrate();
        context.Database.Migrate();

        Assert.Empty(context.Database.GetPendingMigrations());
    }

    [Fact]
    public void The_model_matches_the_migration_snapshot_so_no_new_migration_is_pending()
    {
        using var context = _db.CreateContext();
        // EF Core compares the current model with the last migration's snapshot. If the hand-maintained snapshot were wrong, this would be true.
        Assert.False(context.Database.HasPendingModelChanges());
    }
}
