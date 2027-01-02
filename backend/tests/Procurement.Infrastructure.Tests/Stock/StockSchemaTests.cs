using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Persistence;
using static Procurement.Infrastructure.Tests.Stock.StockTestData;

namespace Procurement.Infrastructure.Tests.Stock;

/// <summary>Checks the real migration. Every database rule is executed by SQLite itself (separate contexts, so EF's change tracker cannot answer for it).</summary>
public class StockSchemaTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private static List<string> Column(ProcurementDbContext context, string sql)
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
    public void Migration_creates_the_stock_tables_and_keeps_the_existing_and_budget_tables()
    {
        using var context = _db.CreateContext();
        var tables = Column(context, "SELECT name FROM sqlite_master WHERE type = 'table'");

        foreach (var expected in new[] { "StockReservations", "StockReservationCheckpoints", "Products", "Suppliers", "BudgetAllocations", "BudgetCommitments", "Orders" })
        {
            Assert.Contains(expected, tables);
        }
    }

    [Fact]
    public void All_five_migrations_are_applied_in_order()
    {
        using var context = _db.CreateContext();
        var applied = context.Database.GetAppliedMigrations().ToList();

        Assert.Equal(5, applied.Count);
        Assert.EndsWith("_InitialCreate", applied[0]);
        Assert.EndsWith("_AddBudgetEvidence", applied[1]);
        Assert.EndsWith("_AddStockReservationEvidence", applied[2]);
        Assert.EndsWith("_AddOrderWorkflow", applied[3]);
        Assert.EndsWith("_AddAssistantConversationHistory", applied[4]);
        Assert.Empty(context.Database.GetPendingMigrations());
    }

    [Fact]
    public void The_model_matches_the_migration_snapshot_so_no_new_migration_is_pending()
    {
        using var context = _db.CreateContext();
        Assert.False(context.Database.HasPendingModelChanges());
    }

    [Fact]
    public void Quantity_is_an_integer_column_and_the_expected_indexes_exist()
    {
        using var context = _db.CreateContext();
        var columns = Column(context, "SELECT name || ':' || type FROM pragma_table_info('StockReservations')");
        var indexes = Column(context, "SELECT name FROM sqlite_master WHERE type = 'index'");

        Assert.Contains("Quantity:INTEGER", columns);
        foreach (var expected in new[]
        {
            "IX_StockReservations_ProductId_Reference", "IX_StockReservations_ProductId_Status", "IX_StockReservations_SupplierId",
            "IX_StockReservationCheckpoints_ProductId",
        })
        {
            Assert.Contains(expected, indexes);
        }
    }

    [Fact]
    public async Task Applying_the_new_migration_to_a_database_that_already_has_data_keeps_that_data()
    {
        var path = Path.Combine(Path.GetTempPath(), $"stock-migration-{Guid.NewGuid():N}.db");
        try
        {
            var options = new DbContextOptionsBuilder<ProcurementDbContext>().UseSqlite($"Data Source={path}").Options;

            await using (var before = new ProcurementDbContext(options))
            {
                // Stop at the Phase 6.3 migration, put real data in, then apply the rest.
                var migrator = before.GetService<IMigrator>();
                migrator.Migrate("20261220070000_AddBudgetEvidence");
                var supplierId = await AddSupplierAsync(before, "Old Supplier");
                await AddProductAsync(before, supplierId, "OLD-SKU", stock: 77);
                before.BudgetAllocations.Add(new BudgetAllocation
                {
                    Department = "Manufacturing", CostCentreCode = "MFG-001", AllocatedCents = 123,
                    PeriodStart = new DateOnly(2026, 4, 1), PeriodEnd = new DateOnly(2027, 3, 31),
                });
                await before.SaveChangesAsync();
            }

            await using (var upgrade = new ProcurementDbContext(options))
            {
                await upgrade.Database.MigrateAsync();
            }

            await using var after = new ProcurementDbContext(options);
            Assert.Equal(77, (await after.Products.AsNoTracking().SingleAsync(p => p.Sku == "OLD-SKU")).StockQuantity);
            Assert.Equal(123L, (await after.BudgetAllocations.AsNoTracking().SingleAsync()).AllocatedCents);
            Assert.Equal(0, await after.StockReservations.CountAsync());
            Assert.Empty(await after.Database.GetPendingMigrationsAsync());
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                File.Delete(path);
            }
            catch (IOException)
            {
            }
        }
    }

    // ---------- constraints executed by SQLite ----------

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task A_reservation_quantity_below_one_is_rejected_by_the_database(long quantity)
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);

        await Assert.ThrowsAsync<DbUpdateException>(() => AddReservationAsync(context, product, supplier, "R-1", quantity));
    }

    [Fact]
    public async Task A_reservation_for_a_missing_product_or_supplier_is_rejected_by_the_database()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);

        await Assert.ThrowsAsync<DbUpdateException>(() => AddReservationAsync(context, product + 100, supplier, "R-1", 5));
        context.ChangeTracker.Clear();
        await Assert.ThrowsAsync<DbUpdateException>(() => AddReservationAsync(context, product, supplier + 100, "R-2", 5));
    }

    [Fact]
    public async Task A_reservation_reference_is_unique_within_a_product_but_can_repeat_across_products()
    {
        await using var context = _db.CreateContext();
        var (supplier, productA) = await AddSupplierWithProductAsync(context, "Supplier A", "SKU-A");
        var productB = await AddProductAsync(context, supplier, "SKU-B");
        await AddReservationAsync(context, productA, supplier, "R-1", 5);
        await AddReservationAsync(context, productB, supplier, "R-1", 5);

        await Assert.ThrowsAsync<DbUpdateException>(() => AddReservationAsync(context, productA, supplier, "R-1", 9));
    }

    [Fact]
    public async Task A_product_can_have_only_one_checkpoint()
    {
        await using var context = _db.CreateContext();
        var (_, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);

        await Assert.ThrowsAsync<DbUpdateException>(() => AddCheckpointAsync(context, product));
    }

    [Fact]
    public async Task A_checkpoint_for_a_missing_product_is_rejected_by_the_database()
    {
        await using var context = _db.CreateContext();
        await Assert.ThrowsAsync<DbUpdateException>(() => AddCheckpointAsync(context, 4242));
    }

    [Fact]
    public async Task Status_is_stored_as_readable_text()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddReservationAsync(context, product, supplier, "R-1", 5, StockReservationStatus.Released);

        Assert.Equal(new[] { "Released" }, Column(context, "SELECT Status FROM StockReservations"));
    }

    // ---------- restrictive deletion (a fresh context loads only the parent, so SQLite, not EF, must refuse) ----------

    [Fact]
    public async Task Deleting_a_product_that_has_reservations_is_refused_by_the_database()
    {
        await using (var arrange = _db.CreateContext())
        {
            var (supplier, product) = await AddSupplierWithProductAsync(arrange);
            await AddReservationAsync(arrange, product, supplier, "R-1", 5);
        }

        await using (var act = _db.CreateContext())
        {
            act.Products.Remove(await act.Products.SingleAsync());
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => act.SaveChangesAsync());
            Assert.IsType<Microsoft.Data.Sqlite.SqliteException>(failure.InnerException);
        }

        await using var assert = _db.CreateContext();
        Assert.Equal(1, await assert.Products.CountAsync());
        Assert.Equal(1, await assert.StockReservations.CountAsync());
    }

    [Fact]
    public async Task Deleting_a_product_that_has_a_checkpoint_is_refused_by_the_database()
    {
        await using (var arrange = _db.CreateContext())
        {
            var (_, product) = await AddSupplierWithProductAsync(arrange);
            await AddCheckpointAsync(arrange, product);
        }

        await using (var act = _db.CreateContext())
        {
            act.Products.Remove(await act.Products.SingleAsync());
            var failure = await Assert.ThrowsAsync<DbUpdateException>(() => act.SaveChangesAsync());
            Assert.IsType<Microsoft.Data.Sqlite.SqliteException>(failure.InnerException);
        }

        await using var assert = _db.CreateContext();
        Assert.Equal(1, await assert.StockReservationCheckpoints.CountAsync());
    }

    [Fact]
    public async Task Deleting_a_supplier_that_has_reservations_is_refused_by_the_database()
    {
        await using (var arrange = _db.CreateContext())
        {
            var (supplier, product) = await AddSupplierWithProductAsync(arrange);
            await AddReservationAsync(arrange, product, supplier, "R-1", 5);
        }

        await using (var act = _db.CreateContext())
        {
            act.Suppliers.Remove(await act.Suppliers.SingleAsync());
            await Assert.ThrowsAsync<DbUpdateException>(() => act.SaveChangesAsync());
        }

        await using var assert = _db.CreateContext();
        Assert.Equal(1, await assert.Suppliers.CountAsync());
    }
}
