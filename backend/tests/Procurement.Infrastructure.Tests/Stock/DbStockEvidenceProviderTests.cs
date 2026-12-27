using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Enums;
using static Procurement.Infrastructure.Tests.Stock.StockTestData;

namespace Procurement.Infrastructure.Tests.Stock;

/// <summary>Tests the real provider against a real (temporary) SQLite database built from the real migrations.</summary>
public class DbStockEvidenceProviderTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    // ---------- on-hand stock: matching ----------

    [Fact]
    public async Task Returns_the_on_hand_stock_for_the_matching_supplier_and_product()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 500);

        var evidence = await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Equal(supplier, evidence!.SupplierId);
        Assert.Equal(product, evidence.ProductId);
        Assert.True(evidence.TracksStock);
        Assert.Equal(500L, evidence.OnHandQuantity);
    }

    [Fact]
    public async Task Different_suppliers_have_their_own_stock_that_is_never_combined()
    {
        await using var context = _db.CreateContext();
        var (supplierA, productA) = await AddSupplierWithProductAsync(context, "Supplier A", "SKU-A", stock: 500);
        var (supplierB, productB) = await AddSupplierWithProductAsync(context, "Supplier B", "SKU-B", stock: 40);
        var provider = Provider(context);

        Assert.Equal(500L, (await provider.GetOnHandAsync(supplierA, productA, CancellationToken.None))!.OnHandQuantity);
        Assert.Equal(40L, (await provider.GetOnHandAsync(supplierB, productB, CancellationToken.None))!.OnHandQuantity);
    }

    [Fact]
    public async Task Several_products_of_one_supplier_are_kept_apart()
    {
        await using var context = _db.CreateContext();
        var supplier = await AddSupplierAsync(context);
        var first = await AddProductAsync(context, supplier, "SKU-1", stock: 10);
        var second = await AddProductAsync(context, supplier, "SKU-2", stock: 20);

        Assert.Equal(10L, (await Provider(context).GetOnHandAsync(supplier, first, CancellationToken.None))!.OnHandQuantity);
        Assert.Equal(20L, (await Provider(context).GetOnHandAsync(supplier, second, CancellationToken.None))!.OnHandQuantity);
    }

    [Fact]
    public async Task A_product_asked_for_under_the_wrong_supplier_returns_nothing()
    {
        await using var context = _db.CreateContext();
        var (_, productA) = await AddSupplierWithProductAsync(context, "Supplier A", "SKU-A");
        var (supplierB, _) = await AddSupplierWithProductAsync(context, "Supplier B", "SKU-B");

        Assert.Null(await Provider(context).GetOnHandAsync(supplierB, productA, CancellationToken.None));
        Assert.Null(await Provider(context).GetReservationsAsync(supplierB, productA, CancellationToken.None));
    }

    [Fact]
    public async Task Unknown_product_or_supplier_returns_nothing()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);

        Assert.Null(await Provider(context).GetOnHandAsync(supplier, product + 100, CancellationToken.None));
        Assert.Null(await Provider(context).GetOnHandAsync(supplier + 100, product, CancellationToken.None));
        Assert.Null(await Provider(context).GetReservationsAsync(supplier, product + 100, CancellationToken.None));
    }

    [Fact]
    public async Task Inactive_product_returns_nothing()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, isActive: false);
        await AddCheckpointAsync(context, product);

        Assert.Null(await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None));
        Assert.Null(await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None));
    }

    [Fact]
    public async Task A_product_without_tracked_stock_reports_no_quantity_and_no_reservations()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 0, tracksStock: false);
        await AddCheckpointAsync(context, product);

        var onHand = await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None);

        Assert.NotNull(onHand);
        Assert.False(onHand!.TracksStock);
        Assert.Null(onHand.OnHandQuantity);
        Assert.Null(await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None));
    }

    [Fact]
    public async Task A_blank_unit_of_measure_makes_the_quantities_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, unit: " ");
        await AddCheckpointAsync(context, product);

        var onHand = await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None);
        var reserved = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Null(onHand!.OnHandQuantity);
        Assert.Null(reserved!.ReservedQuantity);
    }

    [Fact]
    public async Task Zero_stock_is_reported_as_zero_not_as_missing()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 0);

        Assert.Equal(0L, (await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None))!.OnHandQuantity);
    }

    [Fact]
    public async Task The_largest_stock_value_is_reported_exactly()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: int.MaxValue);

        Assert.Equal((long)int.MaxValue, (await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None))!.OnHandQuantity);
    }

    // ---------- reservations: verified zero vs unknown ----------

    [Fact]
    public async Task Without_a_checkpoint_the_reserved_quantity_is_unknown_not_zero()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Null(evidence!.ReservedQuantity);
        Assert.Contains("state=unknown", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task Rows_without_a_checkpoint_are_still_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddReservationAsync(context, product, supplier, "R-1", 10);

        Assert.Null((await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    [Fact]
    public async Task A_checkpoint_with_no_reservations_is_a_verified_zero()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(0L, evidence!.ReservedQuantity);
        Assert.Contains("state=verified", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task A_checkpoint_dated_in_the_future_makes_the_total_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product, Now.UtcDateTime.AddMinutes(1));

        Assert.Null((await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    // ---------- reservations: status semantics ----------

    [Fact]
    public async Task A_single_active_reservation_is_counted()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 150);

        Assert.Equal(150L, (await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    [Fact]
    public async Task Several_active_reservations_are_added_together()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 100);
        await AddReservationAsync(context, product, supplier, "R-2", 50);
        await AddReservationAsync(context, product, supplier, "R-3", 7);

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(157L, evidence!.ReservedQuantity);
        Assert.Contains("active=3", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task Released_and_cancelled_reservations_do_not_reduce_stock()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 40);
        await AddReservationAsync(context, product, supplier, "R-2", 25, StockReservationStatus.Released);
        await AddReservationAsync(context, product, supplier, "R-3", 30, StockReservationStatus.Cancelled);

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(40L, evidence!.ReservedQuantity);
        Assert.Contains("released=1", evidence.Metadata!.Source);
        Assert.Contains("cancelled=1", evidence.Metadata.Source);
    }

    [Fact]
    public async Task Only_released_and_cancelled_reservations_give_a_verified_zero()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 25, StockReservationStatus.Released);
        await AddReservationAsync(context, product, supplier, "R-2", 30, StockReservationStatus.Cancelled);

        Assert.Equal(0L, (await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    [Fact]
    public async Task A_released_row_with_a_damaged_quantity_does_not_matter()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await InsertRawReservationAsync(context, product, supplier, "R-1", 0, "Released");

        Assert.Equal(0L, (await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    // ---------- reservations: expiry (boundary, deterministic clock) ----------

    [Fact]
    public async Task An_active_reservation_that_has_expired_does_not_reduce_stock()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 20, expiresAtUtc: Now.UtcDateTime.AddHours(-1));

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(0L, evidence!.ReservedQuantity);
        Assert.Contains("expired=1", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task A_reservation_expiring_exactly_now_is_expired_and_one_second_later_still_holds()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 20, expiresAtUtc: Now.UtcDateTime);
        await AddReservationAsync(context, product, supplier, "R-2", 5, expiresAtUtc: Now.UtcDateTime.AddSeconds(1));

        Assert.Equal(5L, (await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    [Fact]
    public async Task The_same_reservation_stops_counting_when_the_clock_passes_its_expiry()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 20, expiresAtUtc: Now.UtcDateTime.AddMinutes(30));

        Assert.Equal(20L, (await Provider(context, Now).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
        Assert.Equal(0L, (await Provider(context, Now.AddMinutes(31)).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    // ---------- reservations: supplier and product separation ----------

    [Fact]
    public async Task Reservations_of_another_product_or_supplier_never_reduce_this_stock()
    {
        await using var context = _db.CreateContext();
        var (supplierA, productA) = await AddSupplierWithProductAsync(context, "Supplier A", "SKU-A", stock: 500);
        var (supplierB, productB) = await AddSupplierWithProductAsync(context, "Supplier B", "SKU-B", stock: 500);
        await AddCheckpointAsync(context, productA);
        await AddCheckpointAsync(context, productB);
        await AddReservationAsync(context, productA, supplierA, "R-A", 150);
        await AddReservationAsync(context, productB, supplierB, "R-B", 400);

        Assert.Equal(150L, (await Provider(context).GetReservationsAsync(supplierA, productA, CancellationToken.None))!.ReservedQuantity);
        Assert.Equal(400L, (await Provider(context).GetReservationsAsync(supplierB, productB, CancellationToken.None))!.ReservedQuantity);
    }

    [Fact]
    public async Task A_reservation_row_that_names_a_different_supplier_than_the_product_makes_the_total_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplierA, productA) = await AddSupplierWithProductAsync(context, "Supplier A", "SKU-A");
        var supplierB = await AddSupplierAsync(context, "Supplier B");
        await AddCheckpointAsync(context, productA);
        await AddReservationAsync(context, productA, supplierA, "R-1", 10);
        await AddReservationAsync(context, productA, supplierB, "R-2", 10);

        var evidence = await Provider(context).GetReservationsAsync(supplierA, productA, CancellationToken.None);

        Assert.Null(evidence!.ReservedQuantity);
        Assert.Contains("different supplier", evidence.Metadata!.Source);
    }

    // ---------- reservations: damaged rows fail closed ----------

    [Theory]
    [InlineData("Pending")]
    [InlineData("active")]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("Expired")]
    public async Task An_unrecognised_status_makes_the_total_unknown(string status)
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-OK", 10);
        await InsertRawReservationAsync(context, product, supplier, "R-BAD", 5, status);

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Null(evidence!.ReservedQuantity);
        Assert.Contains("unrecognised status", evidence.Metadata!.Source);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-5)]
    public async Task An_invalid_active_quantity_makes_the_total_unknown(long quantity)
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await InsertRawReservationAsync(context, product, supplier, "R-BAD", quantity, "Active");

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Null(evidence!.ReservedQuantity);
        Assert.Contains("invalid quantity", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task A_reservation_in_another_unit_of_measure_makes_the_total_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, unit: "each");
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 3, unit: "box");

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Null(evidence!.ReservedQuantity);
        Assert.Contains("different unit of measure", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task A_reservation_with_a_blank_reference_makes_the_total_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, " ", 3);

        Assert.Null((await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    [Fact]
    public async Task A_reservation_created_in_the_future_makes_the_total_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 3, createdAtUtc: Now.UtcDateTime.AddMinutes(1));

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Null(evidence!.ReservedQuantity);
        Assert.Contains("created in the future", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task A_reservation_that_expires_before_it_was_created_makes_the_total_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 3, createdAtUtc: Now.UtcDateTime.AddHours(-1), expiresAtUtc: Now.UtcDateTime.AddHours(-2));

        Assert.Null((await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    [Fact]
    public async Task A_total_that_would_overflow_makes_the_total_unknown_instead_of_wrapping()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", long.MaxValue);
        await AddReservationAsync(context, product, supplier, "R-2", 1);

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Null(evidence!.ReservedQuantity);
        Assert.Contains("too large", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task Large_reservation_quantities_are_added_exactly()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 4_000_000_000_000L);
        await AddReservationAsync(context, product, supplier, "R-2", 3L);

        Assert.Equal(4_000_000_000_003L, (await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    [Fact]
    public async Task Reserved_more_than_on_hand_is_reported_as_it_is_for_Governance_to_judge()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 10);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 50);

        Assert.Equal(50L, (await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
        Assert.Equal(10L, (await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None))!.OnHandQuantity);
    }

    // ---------- metadata, freshness inputs, read-only, failures ----------

    [Fact]
    public async Task Evidence_carries_its_source_and_the_clock_time_it_was_read()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, unit: "ream");
        await AddCheckpointAsync(context, product);

        var onHand = await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None);
        var reserved = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(Now, onHand!.Metadata!.ObservedAt);
        Assert.Equal(Now, reserved!.Metadata!.ObservedAt);
        Assert.StartsWith($"sqlite:Products/{product}", onHand.Metadata.Source);
        Assert.Contains("unit=ream", onHand.Metadata.Source);
        Assert.StartsWith($"sqlite:StockReservations/product={product}", reserved.Metadata.Source);
    }

    [Fact]
    public async Task Reading_changes_nothing_in_the_database_or_the_change_tracker()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 500);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 150);

        await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None);
        await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.False(context.ChangeTracker.HasChanges());
        await using var check = _db.CreateContext();
        Assert.Equal(500, (await check.Products.AsNoTracking().SingleAsync()).StockQuantity);
        Assert.Equal(1, await check.StockReservations.CountAsync());
        Assert.Equal(1, await check.StockReservationCheckpoints.CountAsync());
        Assert.Equal(0, await check.Orders.CountAsync());
    }

    [Fact]
    public async Task A_cancelled_request_is_cancelled_not_turned_into_missing_evidence()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider(context).GetOnHandAsync(supplier, product, cts.Token));
    }

    [Fact]
    public async Task A_database_failure_is_not_hidden_as_missing_evidence()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await context.Database.ExecuteSqlRawAsync("DROP TABLE StockReservations");

        await using var fresh = _db.CreateContext();
        await Assert.ThrowsAnyAsync<Exception>(() => Provider(fresh).GetReservationsAsync(supplier, product, CancellationToken.None));
    }

    [Fact]
    public async Task The_provider_can_join_a_transaction_the_caller_already_started()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product);
        await using var transaction = await context.Database.BeginTransactionAsync();

        var evidence = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(0L, evidence!.ReservedQuantity);
        Assert.NotNull(context.Database.CurrentTransaction);
    }
}
