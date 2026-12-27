using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Infrastructure.Persistence;
using static Procurement.Infrastructure.Tests.Stock.StockTestData;

namespace Procurement.Infrastructure.Tests.Stock;

/// <summary>
/// The real database provider feeding the real Phase 6.2 collector and the real PRE-02 policy. The tests never calculate Gamma
/// themselves: they only compare PRE-02's own answer with the expected outcome.
/// </summary>
public class StockGovernanceIntegrationTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private static GovernanceEvidenceCollector Collector(ProcurementDbContext context, DateTimeOffset? now = null) =>
        new(new StockClock(now ?? Now), stockProvider: Provider(context, now));

    private static PolicyResult Pre02(GovernanceCandidate candidate) =>
        new StockHeadroomPolicy(new GovernancePolicyOptions()).Evaluate(candidate);

    /// <summary>Supplier A, product SKU-A with <paramref name="stock"/> on hand and a confirmed reservation list holding <paramref name="reserved"/> in one active reservation.</summary>
    private static async Task<(int SupplierId, int ProductId)> StockedProductAsync(ProcurementDbContext context, int stock = 500, long reserved = 150)
    {
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: stock);
        await AddCheckpointAsync(context, product);
        if (reserved > 0)
        {
            await AddReservationAsync(context, product, supplier, "R-1", reserved);
        }

        return (supplier, product);
    }

    private static async Task<PolicyResult> EvaluateAsync(ProcurementDbContext context, int supplier, int product, int? quantity)
    {
        var candidate = await Collector(context).PrepareAsync(Proposal(supplier, product, quantity));
        return Pre02(candidate);
    }

    // ---------- the worked example: 500 on hand, 150 reserved, 100 requested => 350 available, Gamma 3.5 ----------

    [Fact]
    public async Task Sufficient_available_stock_is_allowed_with_the_documented_example_numbers()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, stock: 500, reserved: 150);

        var result = await EvaluateAsync(context, supplier, product, 100);

        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.Equal("350", result.Evidence["availableStock"]);
        Assert.Equal(3.5, result.GammaHat);
    }

    [Fact]
    public async Task Available_equal_to_the_requested_quantity_is_denied_because_the_comparison_is_strict()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, stock: 500, reserved: 150);

        var result = await EvaluateAsync(context, supplier, product, 350);

        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("stock.insufficient_headroom"));
    }

    [Fact]
    public async Task Headroom_just_above_the_threshold_is_allowed_and_just_below_is_denied()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, stock: 500, reserved: 150); // 350 available

        Assert.Equal(PolicyOutcome.Allowed, (await EvaluateAsync(context, supplier, product, 318)).Outcome);
        Assert.Equal(PolicyOutcome.Denied, (await EvaluateAsync(context, supplier, product, 319)).Outcome);
    }

    [Fact]
    public async Task Requesting_more_than_is_available_is_denied()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, stock: 500, reserved: 150);

        Assert.Equal(PolicyOutcome.Denied, (await EvaluateAsync(context, supplier, product, 351)).Outcome);
    }

    [Fact]
    public async Task Fully_reserved_stock_leaves_zero_available_and_is_denied()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, stock: 500, reserved: 500);

        var result = await EvaluateAsync(context, supplier, product, 1);

        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.Equal("0", result.Evidence["availableStock"]);
    }

    [Fact]
    public async Task Zero_on_hand_stock_is_denied()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, stock: 0, reserved: 0);

        Assert.Equal(PolicyOutcome.Denied, (await EvaluateAsync(context, supplier, product, 1)).Outcome);
    }

    [Fact]
    public async Task Reservations_above_on_hand_are_inconsistent_evidence_and_fail_closed_with_no_negative_available_stock()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, stock: 100, reserved: 150);

        var result = await EvaluateAsync(context, supplier, product, 1);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.reservation_exceeds_on_hand"));
        Assert.False(result.Evidence.ContainsKey("availableStock"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    [InlineData(null)]
    public async Task An_invalid_requested_quantity_fails_closed(int? quantity)
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context);

        var result = await EvaluateAsync(context, supplier, product, quantity);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.quantity_invalid"));
    }

    [Fact]
    public async Task Large_quantities_are_handled_exactly()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, stock: int.MaxValue, reserved: 1_000_000_000);

        var result = await EvaluateAsync(context, supplier, product, 1_000_000);

        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.Equal((int.MaxValue - 1_000_000_000L).ToString(System.Globalization.CultureInfo.InvariantCulture), result.Evidence["availableStock"]);
    }

    [Fact]
    public async Task A_verified_zero_reservation_list_uses_the_whole_on_hand_stock()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, stock: 500, reserved: 0);

        var result = await EvaluateAsync(context, supplier, product, 100);

        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.Equal("500", result.Evidence["availableStock"]);
    }

    [Fact]
    public async Task Released_cancelled_and_expired_reservations_do_not_reduce_what_PRE_02_sees()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 500);
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 150);
        await AddReservationAsync(context, product, supplier, "R-2", 100, StockReservationStatus.Released);
        await AddReservationAsync(context, product, supplier, "R-3", 100, StockReservationStatus.Cancelled);
        await AddReservationAsync(context, product, supplier, "R-4", 100, expiresAtUtc: Now.UtcDateTime.AddHours(-1));

        var result = await EvaluateAsync(context, supplier, product, 100);

        Assert.Equal("350", result.Evidence["availableStock"]);
    }

    [Fact]
    public async Task Another_suppliers_reservations_never_reduce_this_suppliers_available_stock()
    {
        await using var context = _db.CreateContext();
        var (supplierA, productA) = await StockedProductAsync(context, stock: 500, reserved: 150);
        var (supplierB, productB) = await AddSupplierWithProductAsync(context, "Supplier B", "SKU-B", stock: 500);
        await AddCheckpointAsync(context, productB);
        await AddReservationAsync(context, productB, supplierB, "R-B", 450);

        var forA = await EvaluateAsync(context, supplierA, productA, 100);
        var forB = await EvaluateAsync(context, supplierB, productB, 100);

        Assert.Equal("350", forA.Evidence["availableStock"]);
        Assert.Equal("50", forB.Evidence["availableStock"]);
    }

    // ---------- unknown / missing evidence fails closed ----------

    [Fact]
    public async Task Unknown_reservations_are_not_treated_as_zero()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 500); // no checkpoint

        var result = await EvaluateAsync(context, supplier, product, 1);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.reservations_missing"));
    }

    [Fact]
    public async Task An_unrecognised_reservation_status_fails_closed()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context, reserved: 0);
        await InsertRawReservationAsync(context, product, supplier, "R-BAD", 5, "Mystery");

        var result = await EvaluateAsync(context, supplier, product, 1);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.reservations_missing"));
    }

    [Fact]
    public async Task A_unit_of_measure_mismatch_in_a_reservation_fails_closed()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, unit: "each");
        await AddCheckpointAsync(context, product);
        await AddReservationAsync(context, product, supplier, "R-1", 5, unit: "box");

        var result = await EvaluateAsync(context, supplier, product, 1);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.reservations_missing"));
    }

    [Fact]
    public async Task A_missing_product_fails_closed()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context);

        var result = await EvaluateAsync(context, supplier, product + 50, 1);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.on_hand_unavailable"));
        Assert.True(result.HasFinding("stock.reservations_unavailable"));
    }

    [Fact]
    public async Task The_wrong_supplier_for_a_product_fails_closed()
    {
        await using var context = _db.CreateContext();
        var (_, productA) = await StockedProductAsync(context);
        var supplierB = await AddSupplierAsync(context, "Supplier B");

        var result = await EvaluateAsync(context, supplierB, productA, 1);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.on_hand_unavailable"));
    }

    [Fact]
    public async Task An_inactive_product_fails_closed()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, isActive: false);
        await AddCheckpointAsync(context, product);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, (await EvaluateAsync(context, supplier, product, 1)).Outcome);
    }

    [Fact]
    public async Task A_product_without_tracked_stock_fails_closed()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: 0, tracksStock: false);
        await AddCheckpointAsync(context, product);

        var result = await EvaluateAsync(context, supplier, product, 1);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.not_tracked"));
    }

    [Fact]
    public async Task A_collector_without_a_stock_provider_still_fails_closed()
    {
        var candidate = await new GovernanceEvidenceCollector(new StockClock(Now)).PrepareAsync(Proposal(1, 1, 1));

        Assert.Equal(PolicyOutcome.InsufficientEvidence, Pre02(candidate).Outcome);
    }

    [Fact]
    public async Task A_database_failure_becomes_unavailable_evidence_with_the_exception_type_only()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context);
        await context.Database.ExecuteSqlRawAsync("DROP TABLE StockReservations");

        await using var fresh = _db.CreateContext();
        var candidate = await Collector(fresh).PrepareAsync(Proposal(supplier, product, 1));

        Assert.True(candidate.Evidence.StockOnHand.IsAvailable);
        Assert.False(candidate.Evidence.StockReservations.IsAvailable);
        Assert.Contains("provider failed", candidate.Evidence.StockReservations.UnavailableReason);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, Pre02(candidate).Outcome);
    }

    [Fact]
    public async Task An_unavailable_database_is_never_ordinary_denial_or_a_halt()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);

        var result = await EvaluateAsync(context, supplier, product + 99, 1);

        // Ordinary stock evidence failures are InsufficientEvidence (a normal denial path), never an integrity halt.
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.False(result.IsAllowed);
    }

    // ---------- freshness (Governance's existing limits; the clock is fixed, nothing depends on real time) ----------

    [Fact]
    public async Task Fresh_evidence_is_accepted()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context);
        var candidate = await Collector(context).PrepareAsync(Proposal(supplier, product, 100));

        var result = Pre02(candidate with { EvaluatedAt = Now.AddMinutes(1) });

        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
    }

    [Fact]
    public async Task Evidence_exactly_at_the_age_limit_is_accepted_and_one_second_older_is_stale()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context);
        var candidate = await Collector(context).PrepareAsync(Proposal(supplier, product, 100));
        var limit = new GovernancePolicyOptions().StockEvidenceMaxAge;

        var atLimit = Pre02(candidate with { EvaluatedAt = Now + limit });
        var pastLimit = Pre02(candidate with { EvaluatedAt = Now + limit + TimeSpan.FromSeconds(1) });

        Assert.Equal(PolicyOutcome.Allowed, atLimit.Outcome);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, pastLimit.Outcome);
        Assert.True(pastLimit.HasFinding("stock_on_hand.stale"));
        Assert.True(pastLimit.HasFinding("stock_reservations.stale"));
    }

    [Fact]
    public async Task Evidence_dated_too_far_in_the_future_is_rejected()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context);
        var candidate = await Collector(context).PrepareAsync(Proposal(supplier, product, 100));
        var skew = new GovernancePolicyOptions().ClockSkewTolerance;

        var withinSkew = Pre02(candidate with { EvaluatedAt = Now - skew });
        var beyondSkew = Pre02(candidate with { EvaluatedAt = Now - skew - TimeSpan.FromSeconds(1) });

        Assert.Equal(PolicyOutcome.Allowed, withinSkew.Outcome);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, beyondSkew.Outcome);
        Assert.True(beyondSkew.HasFinding("stock_on_hand.timestamp_future"));
    }

    [Fact]
    public async Task Evidence_without_an_observation_time_is_never_treated_as_fresh()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await StockedProductAsync(context);
        var candidate = await Collector(context).PrepareAsync(Proposal(supplier, product, 100));
        var onHand = candidate.Evidence.StockOnHand.Value!;
        var stripped = candidate with
        {
            Evidence = candidate.Evidence with
            {
                StockOnHand = EvidenceResult<StockOnHandEvidence>.Available(onHand with { Metadata = onHand.Metadata! with { ObservedAt = null } }),
            },
        };

        var result = Pre02(stripped);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock_on_hand.timestamp_missing"));
    }

    [Fact]
    public Task The_governance_limit_for_stock_evidence_is_five_minutes()
    {
        Assert.Equal(TimeSpan.FromMinutes(5), new GovernancePolicyOptions().StockEvidenceMaxAge);
        Assert.Equal(TimeSpan.FromMinutes(2), new GovernancePolicyOptions().ClockSkewTolerance);
        return Task.CompletedTask;
    }
}
