using Procurement.Governance.Policies;
using SuperSemantics.Vsl;

namespace Procurement.Governance.Tests.Policies;

public class GammaCalculatorAndOptionsTests
{
    [Fact]
    public void Ratio_divides_whole_numbers()
    {
        Assert.Equal(2.5, GammaCalculator.Ratio(5, 2));
        Assert.Equal(0.0, GammaCalculator.Ratio(0, 7));
    }

    [Theory]
    [InlineData(10L, 0L)]
    [InlineData(10L, -5L)]
    [InlineData(-1L, 5L)]
    [InlineData(long.MaxValue, 5L)]
    [InlineData(5L, long.MaxValue)]
    public void Ratio_returns_null_for_invalid_or_out_of_range_inputs(long numerator, long denominator)
    {
        Assert.Null(GammaCalculator.Ratio(numerator, denominator));
    }

    [Fact]
    public void Ratio_never_returns_nan_or_infinity()
    {
        foreach (var (n, d) in new[] { (0L, 0L), (1L, 0L), (GammaCalculator.MaxSafeInteger, 1L), (GammaCalculator.MaxSafeInteger, GammaCalculator.MaxSafeInteger) })
        {
            var r = GammaCalculator.Ratio(n, d);
            Assert.True(r is null || double.IsFinite(r.Value));
        }
    }

    [Fact]
    public void Vsl_Sufficient_is_strict_at_the_default_threshold()
    {
        Assert.False(new GammaEstimate(1.10).Sufficient(1.10));
        Assert.True(new GammaEstimate(1.1000001).Sufficient(1.10));
        Assert.False(new GammaEstimate(double.NaN).Sufficient(1.10));
        Assert.False(new GammaEstimate(-1.0).Sufficient(1.10));
        Assert.False(new GammaEstimate(0.0).Sufficient(1.10));
    }

    [Fact]
    public void Defaults_are_the_approved_values()
    {
        var o = GovernancePolicyOptions.Default;
        Assert.Equal(1.10, o.BudgetGammaThreshold);
        Assert.Equal(0.00, o.BudgetDelta);
        Assert.Equal(1.10, o.StockGammaThreshold);
        Assert.Equal(0.00, o.StockDelta);
        Assert.Empty(o.Validate());
        Assert.Equal("Governance", GovernancePolicyOptions.SectionName);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(double.NegativeInfinity)]
    [InlineData(0.99)]
    [InlineData(-1.0)]
    public void Invalid_thresholds_are_rejected(double value)
    {
        Assert.NotEmpty(new GovernancePolicyOptions { BudgetGammaThreshold = value }.Validate());
        Assert.NotEmpty(new GovernancePolicyOptions { StockGammaThreshold = value }.Validate());
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-0.01)]
    public void Invalid_deltas_are_rejected(double value)
    {
        Assert.NotEmpty(new GovernancePolicyOptions { BudgetDelta = value }.Validate());
        Assert.NotEmpty(new GovernancePolicyOptions { StockDelta = value }.Validate());
    }

    [Fact]
    public void Invalid_freshness_values_are_rejected()
    {
        Assert.NotEmpty(new GovernancePolicyOptions { SupplierEvidenceMaxAge = TimeSpan.Zero }.Validate());
        Assert.NotEmpty(new GovernancePolicyOptions { StockEvidenceMaxAge = TimeSpan.FromMinutes(-1) }.Validate());
        Assert.NotEmpty(new GovernancePolicyOptions { BudgetAllocationMaxAge = TimeSpan.FromDays(365) }.Validate());
        Assert.NotEmpty(new GovernancePolicyOptions { ClockSkewTolerance = TimeSpan.FromDays(1) }.Validate());
    }

    [Fact]
    public void Every_policy_refuses_invalid_options()
    {
        var bad = new GovernancePolicyOptions { BudgetGammaThreshold = double.NaN };
        Assert.Throws<ArgumentException>(() => bad.ThrowIfInvalid());
        Assert.Throws<ArgumentException>(() => new BudgetHeadroomPolicy(bad));
        Assert.Throws<ArgumentException>(() => new StockHeadroomPolicy(bad));
        Assert.Throws<ArgumentException>(() => new SupplierEligibilityPolicy(bad));
        Assert.Throws<ArgumentException>(() => new DataValidityPolicy(bad));
    }
}
