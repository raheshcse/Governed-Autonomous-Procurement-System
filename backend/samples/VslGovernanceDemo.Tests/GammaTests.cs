using SuperSemantics.Vsl;
using VslGovernanceDemo.Domain;
using VslGovernanceDemo.Governance;

namespace VslGovernanceDemo.Tests;

/// <summary>The monitor (application code) supplies Gamma; VSL only compares it with the threshold.</summary>
public class GammaTests
{
    [Fact]
    public void Gamma_passes_when_the_budget_headroom_is_large_enough()
    {
        var estimate = ProcurementPolicy.EstimateGamma(DemoScenarios.Allowed());

        Assert.Equal(1.25, estimate.GammaHat, precision: 6);   // 1,000.00 / 800.00
        Assert.True(estimate.Sufficient(ProcurementPolicy.GammaThreshold));
    }

    [Fact]
    public void Gamma_fails_when_the_proposal_is_within_budget_but_the_margin_is_too_thin()
    {
        var request = DemoScenarios.DeniedByPreNode();
        Assert.True(request.TotalCents <= request.BudgetCents);   // within budget...

        var estimate = ProcurementPolicy.EstimateGamma(request);

        Assert.Equal(1.0204, estimate.GammaHat, precision: 3);
        Assert.False(estimate.Sufficient(ProcurementPolicy.GammaThreshold));   // ...but not by enough
    }

    [Fact]
    public void Gamma_exactly_on_the_bar_does_not_pass()
    {
        // 1,100.00 / 1,000.00 = 1.1 exactly. VSL requires GammaHat to be strictly greater than the bar.
        var request = DemoScenarios.Allowed() with { Quantity = 50, UnitPriceCents = 2_000, BudgetCents = 110_000 };

        var estimate = ProcurementPolicy.EstimateGamma(request);

        Assert.Equal(1.1, estimate.GammaHat);
        Assert.False(estimate.Sufficient(ProcurementPolicy.GammaThreshold));
    }

    [Fact]
    public void The_declared_estimation_error_can_raise_the_bar()
    {
        var estimate = new GammaEstimate(1.15, deltaEstimationError: 0.2);

        Assert.Equal(1.2, estimate.RequiredGammaHat(Thresholds.RobustGammaDefault), precision: 6);   // max(1.1, 1 + 0.2)
        Assert.False(estimate.Sufficient(Thresholds.RobustGammaDefault));
    }

    [Theory]
    [InlineData(0, 2_000, 100_000)]       // no quantity
    [InlineData(40, 0, 100_000)]          // no price
    [InlineData(40, 2_000, 0)]            // no budget
    public void Unreadable_input_gives_gamma_zero_so_the_gate_fails_closed(int quantity, long unitPriceCents, long budgetCents)
    {
        var request = DemoScenarios.Allowed() with { Quantity = quantity, UnitPriceCents = unitPriceCents, BudgetCents = budgetCents };

        var estimate = ProcurementPolicy.EstimateGamma(request);

        Assert.Equal(0.0, estimate.GammaHat);
        Assert.False(estimate.Sufficient(ProcurementPolicy.GammaThreshold));
    }

    [Fact]
    public void An_arithmetic_overflow_also_fails_closed()
    {
        var request = DemoScenarios.Allowed() with { Quantity = 2, UnitPriceCents = long.MaxValue };

        Assert.Equal(0.0, ProcurementPolicy.EstimateGamma(request).GammaHat);
    }
}
