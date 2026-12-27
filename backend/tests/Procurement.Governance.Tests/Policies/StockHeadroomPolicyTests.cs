using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Policies;

public class StockHeadroomPolicyTests
{
    private static StockHeadroomPolicy Policy(GovernancePolicyOptions? o = null) => new(o ?? Options());

    private static GovernanceCandidate With(Func<GovernanceProposal, GovernanceEvidenceBundle, GovernanceEvidenceBundle> change)
    {
        var p = Proposal();
        return Candidate(p, change(p, Bundle(p)));
    }

    [Fact]
    public void Sufficient_available_stock_is_allowed()
    {
        // available 80 / requested 10 = 8
        var result = Policy().Evaluate(Candidate());
        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.Equal(8.0, result.GammaHat);
        Assert.Equal("80", result.Evidence["availableStock"]);
    }

    [Fact]
    public void Insufficient_available_stock_is_denied()
    {
        var result = Policy().Evaluate(WithStock(onHand: 20, reserved: 10, quantity: 10));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.Equal(1.0, result.GammaHat);
    }

    [Fact]
    public void Gamma_exactly_at_the_threshold_is_denied()
    {
        // available 11 / requested 10 = exactly 1.10
        var result = Policy().Evaluate(WithStock(onHand: 11, reserved: 0, quantity: 10));
        Assert.Equal(1.10, result.GammaHat);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("stock.insufficient_headroom"));
    }

    [Fact]
    public void Gamma_just_above_the_threshold_is_allowed()
    {
        Assert.Equal(PolicyOutcome.Allowed, Policy().Evaluate(WithStock(onHand: 12, reserved: 0, quantity: 10)).Outcome);
        Assert.Equal(PolicyOutcome.Allowed, Policy().Evaluate(WithStock(onHand: 1101, reserved: 0, quantity: 1000)).Outcome);
        Assert.Equal(PolicyOutcome.Denied, Policy().Evaluate(WithStock(onHand: 1100, reserved: 0, quantity: 1000)).Outcome);
    }

    [Fact]
    public void Reservations_reduce_the_available_stock()
    {
        // 100 on hand, 95 reserved -> 5 available / 10 requested
        var result = Policy().Evaluate(WithStock(onHand: 100, reserved: 95, quantity: 10));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.Equal(0.5, result.GammaHat);
    }

    [Fact]
    public void Everything_reserved_is_denied_not_insufficient()
    {
        var result = Policy().Evaluate(WithStock(onHand: 50, reserved: 50, quantity: 10));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.Equal(0.0, result.GammaHat);
    }

    [Fact]
    public void Missing_reservations_are_not_treated_as_zero()
    {
        var result = Policy().Evaluate(With((p, b) => b with { StockReservations = Missing<StockReservationEvidence>() }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.reservations_unavailable"));
        Assert.Null(result.GammaHat);
    }

    [Fact]
    public void Reservation_quantity_that_is_null_is_not_treated_as_zero()
    {
        var result = Policy().Evaluate(With((p, b) => b with { StockReservations = Avail(Reservations(p) with { ReservedQuantity = null }) }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.reservations_missing"));
    }

    [Fact]
    public void Missing_on_hand_stock_fails_closed()
    {
        var result = Policy().Evaluate(With((p, b) => b with { StockOnHand = Missing<StockOnHandEvidence>() }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.on_hand_unavailable"));
    }

    [Fact]
    public void Stock_evidence_for_another_supplier_is_rejected_and_never_combined()
    {
        var result = Policy().Evaluate(With((p, b) => b with
        {
            StockOnHand = Avail(OnHand(p) with { SupplierId = 2 }),
            StockReservations = Avail(Reservations(p) with { SupplierId = 2 }),
        }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.supplier_mismatch"));
        Assert.True(result.HasFinding("stock.reservation_supplier_mismatch"));
    }

    [Fact]
    public void Stock_evidence_for_another_product_is_rejected()
    {
        var result = Policy().Evaluate(With((p, b) => b with { StockOnHand = Avail(OnHand(p) with { ProductId = 7 }) }));
        Assert.True(result.HasFinding("stock.product_mismatch"));
        Assert.False(result.IsAllowed);
    }

    [Fact]
    public void Product_without_tracked_stock_fails_closed()
    {
        var result = Policy().Evaluate(With((p, b) => b with { StockOnHand = Avail(OnHand(p) with { TracksStock = false, OnHandQuantity = null }) }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.not_tracked"));
    }

    [Fact]
    public void Negative_quantities_fail_closed()
    {
        Assert.True(Policy().Evaluate(With((p, b) => b with { StockOnHand = Avail(OnHand(p, -5)) })).HasFinding("stock.on_hand_negative"));
        Assert.True(Policy().Evaluate(With((p, b) => b with { StockReservations = Avail(Reservations(p, -5)) })).HasFinding("stock.reservation_negative"));
    }

    [Fact]
    public void Reservations_larger_than_on_hand_are_inconsistent_and_fail_closed()
    {
        var result = Policy().Evaluate(WithStock(onHand: 10, reserved: 20, quantity: 5));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.reservation_exceeds_on_hand"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Invalid_requested_quantity_fails_closed_instead_of_dividing(int quantity)
    {
        var p = Proposal() with { Quantity = quantity, TotalCents = 0 };
        var result = Policy().Evaluate(Candidate(p, Bundle(p)));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.quantity_invalid"));
        Assert.Null(result.GammaHat);
    }

    [Fact]
    public void Missing_requested_quantity_fails_closed()
    {
        var p = Proposal() with { Quantity = null };
        Assert.False(Policy().Evaluate(Candidate(p, Bundle(p))).IsAllowed);
    }

    [Fact]
    public void Stale_stock_evidence_fails_closed()
    {
        var stale = Options().StockEvidenceMaxAge + TimeSpan.FromSeconds(1);
        var result = Policy().Evaluate(With((p, b) => b with { StockOnHand = Avail(OnHand(p, age: stale)) }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock_on_hand.stale"));
    }

    [Fact]
    public void Quantities_beyond_the_exact_range_fail_closed()
    {
        var result = Policy().Evaluate(WithStock(onHand: long.MaxValue, reserved: 0, quantity: 10));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("stock.on_hand_out_of_range"));
    }

    [Fact]
    public void A_stricter_configured_threshold_is_respected()
    {
        var options = new GovernancePolicyOptions { StockGammaThreshold = 2.0 };
        Assert.Equal(PolicyOutcome.Denied, Policy(options).Evaluate(WithStock(onHand: 20, reserved: 0, quantity: 10)).Outcome);
        Assert.Equal(PolicyOutcome.Allowed, Policy(options).Evaluate(WithStock(onHand: 21, reserved: 0, quantity: 10)).Outcome);
    }

    [Fact]
    public void The_model_confidence_cannot_influence_the_result()
    {
        // The policy only accepts the proposal and evidence; the same candidate always gives the same Gamma.
        var c = WithStock(onHand: 11, reserved: 0, quantity: 10);
        Assert.Equal(Policy().Evaluate(c).GammaHat, Policy().Evaluate(c).GammaHat);
    }

    // ---------- Phase 6.4 review: unit of measure ----------

    [Fact]
    public void Matching_units_are_allowed_even_when_the_case_or_spacing_differs()
    {
        var result = Policy().Evaluate(With((p, b) => b with
        {
            StockOnHand = Avail(OnHand(p, 100) with { UnitOfMeasure = " EACH " }),
            StockReservations = Avail(Reservations(p, 10) with { UnitOfMeasure = "Each" }),
        }));
        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.False(result.HasFinding("stock.unit_mismatch"));
    }

    [Fact]
    public void On_hand_counted_in_a_different_unit_is_not_compared()
    {
        var result = Policy().Evaluate(With((p, b) => b with { StockOnHand = Avail(OnHand(p, 1000) with { UnitOfMeasure = "box" }) }));
        Assert.NotEqual(PolicyOutcome.Allowed, result.Outcome);
        Assert.True(result.HasFinding("stock.unit_mismatch"));
    }

    [Fact]
    public void Reservations_counted_in_a_different_unit_are_not_compared()
    {
        var result = Policy().Evaluate(With((p, b) => b with { StockReservations = Avail(Reservations(p, 0) with { UnitOfMeasure = "box" }) }));
        Assert.NotEqual(PolicyOutcome.Allowed, result.Outcome);
        Assert.True(result.HasFinding("stock.reservation_unit_mismatch"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Stock_evidence_without_a_unit_is_not_trusted(string? unit)
    {
        var onHand = Policy().Evaluate(With((p, b) => b with { StockOnHand = Avail(OnHand(p, 100) with { UnitOfMeasure = unit }) }));
        Assert.NotEqual(PolicyOutcome.Allowed, onHand.Outcome);
        Assert.True(onHand.HasFinding("stock.unit_missing"));

        var reserved = Policy().Evaluate(With((p, b) => b with { StockReservations = Avail(Reservations(p, 0) with { UnitOfMeasure = unit }) }));
        Assert.NotEqual(PolicyOutcome.Allowed, reserved.Outcome);
        Assert.True(reserved.HasFinding("stock.reservation_unit_missing"));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    public void A_proposal_without_a_unit_cannot_be_compared_with_stock(string? unit)
    {
        var result = Policy().Evaluate(With((p, b) => b));
        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);

        var candidate = With((p, b) => b);
        var changed = candidate with { Proposal = candidate.Proposal with { UnitOfMeasure = unit } };
        var changedResult = Policy().Evaluate(changed);
        Assert.NotEqual(PolicyOutcome.Allowed, changedResult.Outcome);
        Assert.True(changedResult.HasFinding("stock.proposal_unit_missing"));
    }
}
