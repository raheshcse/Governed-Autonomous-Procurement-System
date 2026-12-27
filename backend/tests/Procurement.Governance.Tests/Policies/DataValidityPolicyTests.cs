using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Policies;

public class DataValidityPolicyTests
{
    private static DataValidityPolicy Policy() => new(Options());

    private static PolicyResult Eval(GovernanceProposal p, GovernanceEvidenceBundle? bundle = null, DateTimeOffset? now = null) =>
        Policy().Evaluate(Candidate(p, bundle ?? Bundle(p), now));

    [Fact]
    public void Complete_valid_fresh_consistent_evidence_is_allowed()
    {
        var result = Policy().Evaluate(Candidate());
        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.Equal("0", result.Evidence["findingCount"]);
    }

    [Theory]
    [InlineData("runId")]
    [InlineData("industry")]
    [InlineData("item")]
    [InlineData("costCentre")]
    public void Missing_identifiers_fail_closed(string which)
    {
        var p = which switch
        {
            "runId" => Proposal() with { RunId = null },
            "industry" => Proposal() with { IndustryCode = " " },
            "item" => Proposal() with { ItemDescription = null },
            _ => Proposal() with { CostCentreCode = "" },
        };
        var result = Eval(p);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.Null(result.TerminalState);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-3)]
    public void Invalid_quantity_fails_closed(int quantity)
    {
        var result = Eval(Proposal() with { Quantity = quantity });
        Assert.True(result.HasFinding("proposal.quantity_invalid"));
    }

    [Fact]
    public void Missing_quantity_fails_closed()
    {
        Assert.True(Eval(Proposal() with { Quantity = null }).HasFinding("proposal.quantity_invalid"));
    }

    [Fact]
    public void Negative_prices_fail_closed()
    {
        Assert.True(Eval(Proposal() with { UnitPriceCents = -1 }).HasFinding("proposal.unit_price_negative"));
        Assert.True(Eval(Proposal() with { TotalCents = -1 }).HasFinding("proposal.total_negative"));
    }

    [Theory]
    [InlineData("USD")]
    [InlineData("nzd")]
    [InlineData("")]
    [InlineData(null)]
    public void Invalid_currency_fails_closed(string? currency)
    {
        Assert.True(Eval(Proposal() with { Currency = currency }).HasFinding("proposal.currency_invalid"));
    }

    [Fact]
    public void Total_that_is_not_unit_price_times_quantity_fails_closed()
    {
        Assert.True(Eval(Proposal() with { TotalCents = 49999 }).HasFinding("proposal.total_inconsistent"));
    }

    [Fact]
    public void Price_times_quantity_overflow_fails_closed_instead_of_throwing()
    {
        var p = Proposal() with { Quantity = 4, UnitPriceCents = long.MaxValue / 2, TotalCents = 1 };
        var result = Eval(p);
        Assert.False(result.IsAllowed);
    }

    [Fact]
    public void Invalid_supplier_status_fails_closed()
    {
        var p = Proposal();
        var bundle = Bundle(p) with { Supplier = Avail(Supplier(p, (SupplierComplianceStatus)42)) };
        Assert.True(Eval(p, bundle).HasFinding("supplier.status_invalid"));
    }

    [Fact]
    public void Inconsistent_product_supplier_relationship_fails_closed()
    {
        var p = Proposal();
        var bundle = Bundle(p) with { Supplier = Avail(Supplier(p) with { ProductSupplierId = 9 }) };
        Assert.True(Eval(p, bundle).HasFinding("supplier.product_supplier_mismatch"));
    }

    [Fact]
    public void Missing_timestamp_fails_closed()
    {
        var p = Proposal();
        var noTime = Supplier(p) with { Metadata = new EvidenceMetadata("x", null) };
        var bundle = Bundle(p) with { Supplier = Avail(noTime) };
        Assert.True(Eval(p, bundle).HasFinding("supplier.timestamp_missing"));
    }

    [Fact]
    public void Future_timestamp_fails_closed_beyond_the_skew_tolerance_but_not_within_it()
    {
        var p = Proposal();
        var tolerance = Options().ClockSkewTolerance;

        var farFuture = Supplier(p) with { Metadata = new EvidenceMetadata("x", Now + tolerance + TimeSpan.FromSeconds(1)) };
        Assert.True(Eval(p, Bundle(p) with { Supplier = Avail(farFuture) }).HasFinding("supplier.timestamp_future"));

        var slightFuture = Supplier(p) with { Metadata = new EvidenceMetadata("x", Now + tolerance) };
        Assert.True(Eval(p, Bundle(p) with { Supplier = Avail(slightFuture) }).IsAllowed);
    }

    [Fact]
    public void Stale_evidence_fails_closed_for_each_evidence_type()
    {
        var p = Proposal();
        var o = Options();
        var stale = Bundle(p) with
        {
            Supplier = Avail(Supplier(p, age: o.SupplierEvidenceMaxAge + TimeSpan.FromSeconds(1))),
            Relevance = Avail(Relevance(p, age: o.RelevanceEvidenceMaxAge + TimeSpan.FromSeconds(1))),
            BudgetAllocation = Avail(Allocation(p, age: o.BudgetAllocationMaxAge + TimeSpan.FromSeconds(1))),
            BudgetCommitments = Avail(Commitments(p, age: o.BudgetCommitmentMaxAge + TimeSpan.FromSeconds(1))),
            StockOnHand = Avail(OnHand(p, age: o.StockEvidenceMaxAge + TimeSpan.FromSeconds(1))),
            StockReservations = Avail(Reservations(p, age: o.StockEvidenceMaxAge + TimeSpan.FromSeconds(1))),
        };
        var result = Eval(p, stale);
        foreach (var code in new[] { "supplier.stale", "relevance.stale", "budget_allocation.stale", "budget_commitments.stale", "stock_on_hand.stale", "stock_reservations.stale" })
        {
            Assert.True(result.HasFinding(code), code);
        }
    }

    [Fact]
    public void Missing_authoritative_evidence_fails_closed_and_all_problems_are_reported_together()
    {
        var p = Proposal();
        var result = Policy().Evaluate(Candidate(p, GovernanceEvidenceBundle.Unavailable("test")));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        foreach (var code in new[] { "supplier.evidence_unavailable", "relevance.evidence_unavailable", "budget.allocation_unavailable", "budget.commitments_unavailable", "stock.on_hand_unavailable", "stock.reservations_unavailable" })
        {
            Assert.True(result.HasFinding(code), code);
        }
    }

    [Fact]
    public void Inconsistent_evidence_across_items_fails_closed()
    {
        var p = Proposal();
        var bundle = Bundle(p) with
        {
            BudgetCommitments = Avail(Commitments(p) with { PeriodEnd = new DateOnly(2026, 12, 31) }),
            StockReservations = Avail(Reservations(p, reserved: 500)),
        };
        var result = Eval(p, bundle);
        Assert.True(result.HasFinding("budget.period_mismatch"));
        Assert.True(result.HasFinding("stock.reservation_exceeds_on_hand"));
    }
}
