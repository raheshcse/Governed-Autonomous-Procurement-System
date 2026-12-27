using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Persistence;
using static Procurement.Infrastructure.Tests.Stock.StockTestData;

namespace Procurement.Infrastructure.Tests.Stock;

/// <summary>
/// Phase 6.4 final review: unit of measure, checkpoint reliability, supplier/product consistency in real SQLite,
/// and the documented limit of the two-call stock read. Every test runs against a real SQLite database built from the real migrations.
/// </summary>
public class StockReviewHardeningTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private static GovernanceEvidenceCollector Collector(IStockEvidenceProvider provider) =>
        new(new StockClock(Now), stockProvider: provider);

    private static PolicyResult Pre02(GovernanceCandidate candidate) =>
        new StockHeadroomPolicy(new GovernancePolicyOptions()).Evaluate(candidate);

    // ---------- C. unit of measure ----------

    [Fact]
    public async Task Both_evidence_records_carry_the_product_unit()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, unit: "ream");
        await AddCheckpointAsync(context, product);

        var onHand = await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None);
        var reserved = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal("ream", onHand!.UnitOfMeasure);
        Assert.Equal("ream", reserved!.UnitOfMeasure);
    }

    [Fact]
    public async Task A_blank_product_unit_is_reported_as_no_unit()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, unit: " ");
        await AddCheckpointAsync(context, product);

        var onHand = await Provider(context).GetOnHandAsync(supplier, product, CancellationToken.None);
        var reserved = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Null(onHand!.UnitOfMeasure);
        Assert.Null(onHand.OnHandQuantity);
        Assert.Null(reserved!.UnitOfMeasure);
        Assert.Null(reserved.ReservedQuantity);
    }

    [Fact]
    public async Task A_proposal_in_another_unit_is_never_allowed_by_PRE_02()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 5000, unit: "each");
        await AddCheckpointAsync(context, product);

        var candidate = await Collector(Provider(context)).PrepareAsync(Proposal(supplier, product, 1, unit: "box"));
        var result = Pre02(candidate);

        Assert.NotEqual(PolicyOutcome.Allowed, result.Outcome);
        Assert.True(result.HasFinding("stock.unit_mismatch"));
        Assert.True(result.HasFinding("stock.reservation_unit_mismatch"));
    }

    [Fact]
    public async Task A_proposal_in_the_product_unit_is_still_allowed()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 5000, unit: "ream");
        await AddCheckpointAsync(context, product);

        var candidate = await Collector(Provider(context)).PrepareAsync(Proposal(supplier, product, 10, unit: "ream"));

        Assert.Equal(PolicyOutcome.Allowed, Pre02(candidate).Outcome);
    }

    // ---------- D. checkpoint reliability ----------

    [Fact]
    public async Task A_reservation_created_after_the_checkpoint_makes_the_total_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product, Now.UtcDateTime.AddHours(-2));
        await AddReservationAsync(context, product, supplier, "R-1", 10, createdAtUtc: Now.UtcDateTime.AddHours(-1));

        var reserved = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.NotNull(reserved);
        Assert.Null(reserved!.ReservedQuantity);
        Assert.Contains("state=unknown", reserved.Metadata!.Source);
        Assert.Contains("after the checkpoint", reserved.Metadata.Source);
    }

    [Fact]
    public async Task A_reservation_changed_after_the_checkpoint_makes_the_total_unknown()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product, Now.UtcDateTime.AddHours(-2));
        await AddReservationAsync(context, product, supplier, "R-1", 10, createdAtUtc: Now.UtcDateTime.AddHours(-3));
        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"StockReservations\" SET \"Status\" = {nameof(StockReservationStatus.Released)}, \"UpdatedAtUtc\" = {Now.UtcDateTime.AddHours(-1)}");

        var reserved = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Null(reserved!.ReservedQuantity);
        Assert.Contains("after the checkpoint", reserved.Metadata!.Source);
    }

    [Fact]
    public async Task A_reservation_with_exactly_the_checkpoint_time_is_accepted()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        var verified = Now.UtcDateTime.AddHours(-2);
        await AddCheckpointAsync(context, product, verified);
        await AddReservationAsync(context, product, supplier, "R-1", 10, createdAtUtc: verified);

        var reserved = await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(10, reserved!.ReservedQuantity);
    }

    [Fact]
    public async Task A_refreshed_checkpoint_makes_the_list_trusted_again()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await AddCheckpointAsync(context, product, Now.UtcDateTime.AddHours(-2));
        await AddReservationAsync(context, product, supplier, "R-1", 10, createdAtUtc: Now.UtcDateTime.AddHours(-1));
        Assert.Null((await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);

        await context.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE \"StockReservationCheckpoints\" SET \"VerifiedAtUtc\" = {Now.UtcDateTime.AddMinutes(-5)} WHERE \"ProductId\" = {product}");

        Assert.Equal(10, (await Provider(context).GetReservationsAsync(supplier, product, CancellationToken.None))!.ReservedQuantity);
    }

    [Fact]
    public async Task A_stale_checkpoint_is_never_a_verified_zero_in_PRE_02()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 5000);
        await AddCheckpointAsync(context, product, Now.UtcDateTime.AddHours(-2));
        await AddReservationAsync(context, product, supplier, "R-1", 4999, createdAtUtc: Now.UtcDateTime.AddHours(-1));

        var candidate = await Collector(Provider(context)).PrepareAsync(Proposal(supplier, product, 1));
        var result = Pre02(candidate);

        Assert.NotEqual(PolicyOutcome.Allowed, result.Outcome);
        Assert.True(result.HasFinding("stock.reservations_missing"));
    }

    // ---------- B. supplier / product consistency in real SQLite ----------

    [Fact]
    public async Task The_database_alone_accepts_a_reservation_for_a_different_valid_supplier_but_the_provider_fails_closed()
    {
        await using var context = _db.CreateContext();
        var (supplierA, product) = await AddSupplierWithProductAsync(context, stock: 5000);
        var supplierB = await AddSupplierAsync(context, "Other Supplier Ltd");
        await AddCheckpointAsync(context, product);

        // Both foreign keys are valid, so SQLite accepts the row (documented limitation: no composite foreign key).
        await AddReservationAsync(context, product, supplierB, "R-X", 4999);
        Assert.Equal(1, await context.StockReservations.CountAsync());

        // The provider does not trust it: the total is unknown and PRE-02 cannot allow.
        var candidate = await Collector(Provider(context)).PrepareAsync(Proposal(supplierA, product, 1));
        var result = Pre02(candidate);
        Assert.NotEqual(PolicyOutcome.Allowed, result.Outcome);
        Assert.True(result.HasFinding("stock.reservations_missing"));
    }

    [Fact]
    public async Task Asking_about_the_other_supplier_returns_no_evidence_at_all()
    {
        await using var context = _db.CreateContext();
        var (_, product) = await AddSupplierWithProductAsync(context);
        var supplierB = await AddSupplierAsync(context, "Other Supplier Ltd");
        await AddCheckpointAsync(context, product);

        Assert.Null(await Provider(context).GetOnHandAsync(supplierB, product, CancellationToken.None));
        Assert.Null(await Provider(context).GetReservationsAsync(supplierB, product, CancellationToken.None));
    }

    // ---------- A. the two interface calls are separate reads (documented limitation) ----------

    /// <summary>Wraps the real provider and changes the database between the on-hand read and the reservations read.</summary>
    private sealed class ChangingProvider : IStockEvidenceProvider
    {
        private readonly IStockEvidenceProvider _inner;
        private readonly Func<Task> _betweenCalls;

        public ChangingProvider(IStockEvidenceProvider inner, Func<Task> betweenCalls)
        {
            _inner = inner;
            _betweenCalls = betweenCalls;
        }

        public async Task<StockOnHandEvidence?> GetOnHandAsync(int supplierId, int productId, CancellationToken cancellationToken)
        {
            var result = await _inner.GetOnHandAsync(supplierId, productId, cancellationToken);
            await _betweenCalls();
            return result;
        }

        public Task<StockReservationEvidence?> GetReservationsAsync(int supplierId, int productId, CancellationToken cancellationToken) =>
            _inner.GetReservationsAsync(supplierId, productId, cancellationToken);
    }

    [Fact]
    public async Task The_two_reads_are_not_one_snapshot_but_a_reservation_added_in_between_cannot_be_allowed()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 500);
        await AddCheckpointAsync(context, product);

        var provider = new ChangingProvider(Provider(context), async () =>
        {
            // Another writer adds a reservation after the on-hand read but before the reservations read.
            await using var other = _db.CreateContext();
            await AddReservationAsync(other, product, supplier, "R-LATE", 600, createdAtUtc: Earlier);
            await other.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE \"StockReservationCheckpoints\" SET \"VerifiedAtUtc\" = {Now.UtcDateTime.AddMinutes(-1)} WHERE \"ProductId\" = {product}");
        });

        var candidate = await Collector(provider).PrepareAsync(Proposal(supplier, product, 1));

        // The on-hand value came from before the change and the reserved value from after it: not atomic.
        var onHand = candidate.Evidence.StockOnHand.Value!;
        var reserved = candidate.Evidence.StockReservations.Value!;
        Assert.Equal(500, onHand.OnHandQuantity);
        Assert.Equal(600, reserved.ReservedQuantity);

        // PRE-02 still fails closed because the mixed numbers are impossible (reserved is larger than on-hand).
        var result = Pre02(candidate);
        Assert.NotEqual(PolicyOutcome.Allowed, result.Outcome);
        Assert.True(result.HasFinding("stock.reservation_exceeds_on_hand"));
    }
}
