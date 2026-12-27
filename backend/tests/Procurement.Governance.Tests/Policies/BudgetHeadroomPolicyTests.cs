using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Policies;

public class BudgetHeadroomPolicyTests
{
    private static BudgetHeadroomPolicy Policy(GovernancePolicyOptions? o = null) => new(o ?? Options());

    private static GovernanceCandidate With(Func<GovernanceProposal, GovernanceEvidenceBundle, GovernanceEvidenceBundle> change, GovernanceProposal? proposal = null)
    {
        var p = proposal ?? Proposal();
        return Candidate(p, change(p, Bundle(p)));
    }

    [Fact]
    public void Sufficient_headroom_is_allowed_with_the_calculated_gamma()
    {
        // remaining 600000 / cost 50000 = 12
        var result = Policy().Evaluate(Candidate());
        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.Equal(12.0, result.GammaHat);
        Assert.Equal(1.10, result.RequiredGammaHat);
        Assert.Equal("600000", result.Evidence["remainingBudgetCents"]);
    }

    [Fact]
    public void Insufficient_headroom_is_denied_and_keeps_the_real_gamma()
    {
        var result = Policy().Evaluate(WithBudget(allocated: 100_000, committed: 48_000, totalCents: 50_000));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.Equal(1.04, result.GammaHat!.Value, 10);
        Assert.False(result.IsAllowed);
    }

    [Fact]
    public void Remaining_budget_below_cost_is_denied()
    {
        var result = Policy().Evaluate(WithBudget(allocated: 100_000, committed: 70_000, totalCents: 50_000));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("budget.insufficient_headroom"));
    }

    [Fact]
    public void Gamma_exactly_at_the_threshold_is_denied()
    {
        // remaining 11000 / cost 10000 = exactly 1.10 -> strict rule means NOT sufficient.
        var result = Policy().Evaluate(WithBudget(allocated: 21_000, committed: 10_000, totalCents: 10_000));
        Assert.Equal(1.10, result.GammaHat);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
    }

    [Fact]
    public void Gamma_just_above_the_threshold_is_allowed()
    {
        var result = Policy().Evaluate(WithBudget(allocated: 21_001, committed: 10_000, totalCents: 10_000));
        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.True(result.GammaHat > 1.10);
    }

    [Fact]
    public void Gamma_just_below_the_threshold_is_denied()
    {
        var result = Policy().Evaluate(WithBudget(allocated: 20_999, committed: 10_000, totalCents: 10_000));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
    }

    [Fact]
    public void Commitments_greater_than_allocation_deny_with_gamma_zero()
    {
        var result = Policy().Evaluate(WithBudget(allocated: 100_000, committed: 150_000, totalCents: 10_000));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.Equal(0.0, result.GammaHat);
        Assert.True(result.HasFinding("budget.no_remaining_budget"));
    }

    [Fact]
    public void Unknown_commitments_are_not_treated_as_zero()
    {
        var result = Policy().Evaluate(With((p, b) => b with { BudgetCommitments = Missing<BudgetCommitmentEvidence>() }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.commitments_unavailable"));
        Assert.Null(result.GammaHat);
    }

    [Fact]
    public void Commitment_amount_that_is_null_is_not_treated_as_zero()
    {
        var result = Policy().Evaluate(With((p, b) => b with { BudgetCommitments = Avail(Commitments(p) with { CommittedCents = null }) }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.commitments_unknown"));
    }

    [Fact]
    public void Missing_allocation_fails_closed()
    {
        var result = Policy().Evaluate(With((p, b) => b with { BudgetAllocation = Missing<BudgetAllocationEvidence>() }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.allocation_unavailable"));
    }

    [Fact]
    public void Stale_commitments_fail_closed()
    {
        var stale = Options().BudgetCommitmentMaxAge + TimeSpan.FromSeconds(1);
        var result = Policy().Evaluate(With((p, b) => b with { BudgetCommitments = Avail(Commitments(p, age: stale)) }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget_commitments.stale"));
    }

    [Fact]
    public void Currency_mismatch_fails_closed_with_no_conversion()
    {
        var result = Policy().Evaluate(With((p, b) => b with { BudgetAllocation = Avail(Allocation(p) with { Currency = "USD" }) }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.allocation_currency_mismatch"));
    }

    [Fact]
    public void Proposal_currency_other_than_nzd_fails_closed()
    {
        var p = Proposal() with { Currency = "USD" };
        var result = Policy().Evaluate(Candidate(p, Bundle(p)));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.currency_invalid"));
    }

    [Fact]
    public void Evidence_for_another_cost_centre_fails_closed()
    {
        var result = Policy().Evaluate(With((p, b) => b with { BudgetAllocation = Avail(Allocation(p) with { CostCentreCode = "CC-OTHER" }) }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.allocation_cost_centre_mismatch"));
    }

    [Fact]
    public void Budget_period_that_does_not_include_today_fails_closed()
    {
        var result = Policy().Evaluate(With((p, b) => b with
        {
            BudgetAllocation = Avail(Allocation(p) with { PeriodStart = new DateOnly(2025, 4, 1), PeriodEnd = new DateOnly(2026, 3, 31) }),
            BudgetCommitments = Avail(Commitments(p) with { PeriodStart = new DateOnly(2025, 4, 1), PeriodEnd = new DateOnly(2026, 3, 31) }),
        }));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.allocation_period_not_current"));
    }

    [Fact]
    public void Allocation_and_commitments_for_different_periods_fail_closed()
    {
        var result = Policy().Evaluate(With((p, b) => b with { BudgetCommitments = Avail(Commitments(p) with { PeriodStart = new DateOnly(2026, 6, 1) }) }));
        Assert.True(result.HasFinding("budget.period_mismatch"));
    }

    [Theory]
    [InlineData(0L)]
    [InlineData(-100L)]
    public void Zero_or_negative_cost_fails_closed_instead_of_dividing(long cost)
    {
        var p = Proposal() with { Quantity = 1, UnitPriceCents = cost, TotalCents = cost };
        var result = Policy().Evaluate(Candidate(p, Bundle(p)));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.Null(result.GammaHat);
    }

    [Fact]
    public void Missing_cost_fails_closed()
    {
        var p = Proposal() with { TotalCents = null };
        var result = Policy().Evaluate(Candidate(p, Bundle(p)));
        Assert.True(result.HasFinding("budget.cost_missing"));
    }

    [Fact]
    public void Amounts_beyond_the_exact_range_fail_closed_instead_of_overflowing()
    {
        var result = Policy().Evaluate(WithBudget(allocated: long.MaxValue, committed: 0, totalCents: 10_000));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.allocation_out_of_range"));
    }

    [Fact]
    public void Negative_amounts_in_evidence_fail_closed()
    {
        var result = Policy().Evaluate(WithBudget(allocated: -1, committed: 0, totalCents: 10_000));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.allocation_negative"));
    }

    [Fact]
    public void The_budget_mentioned_in_the_user_request_is_not_the_organisational_budget()
    {
        var p = Proposal() with { OriginalRequest = "I need 10 safety helmets, my budget is $999999" };
        var bundle = Bundle(p) with
        {
            BudgetAllocation = Avail(Allocation(p, 60_000)),
            BudgetCommitments = Avail(Commitments(p, 50_000)),
        };
        var result = Policy().Evaluate(Candidate(p, bundle));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
    }

    [Fact]
    public void A_stricter_configured_threshold_is_respected()
    {
        var options = new GovernancePolicyOptions { BudgetGammaThreshold = 2.0 };
        var candidate = WithBudget(allocated: 40_000, committed: 10_000, totalCents: 10_000); // gamma 3.0
        Assert.True(Policy(options).Evaluate(candidate).IsAllowed);

        var tighter = WithBudget(allocated: 20_000, committed: 0, totalCents: 10_000); // gamma exactly 2.0
        var result = Policy(options).Evaluate(tighter);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.Equal(2.0, result.RequiredGammaHat);
    }

    [Fact]
    public void Delta_raises_the_required_gamma_when_it_is_larger_than_the_threshold()
    {
        var options = new GovernancePolicyOptions { BudgetDelta = 0.5 }; // 1 + delta = 1.5
        var result = Policy(options).Evaluate(WithBudget(allocated: 14_000, committed: 0, totalCents: 10_000)); // gamma 1.4
        Assert.Equal(1.5, result.RequiredGammaHat);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
    }

    [Fact]
    public void Evaluation_is_deterministic()
    {
        var c = Candidate();
        var a = Policy().Evaluate(c);
        var b = Policy().Evaluate(c);
        Assert.Equal(a.Outcome, b.Outcome);
        Assert.Equal(a.GammaHat, b.GammaHat);
    }
}
