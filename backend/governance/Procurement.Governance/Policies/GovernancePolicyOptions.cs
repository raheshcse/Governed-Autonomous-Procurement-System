using System.Globalization;

namespace Procurement.Governance.Policies;

/// <summary>
/// The single place where governance thresholds and evidence freshness rules are configured. Policies read these values; they never
/// hard-code their own. The defaults are the approved Phase 6 values (Gamma thresholds 1.10 with delta 0.00) plus documented freshness defaults.
///
/// The acceptance rule is always the VSL rule: GammaHat must be STRICTLY greater than max(threshold, 1 + delta).
/// </summary>
public sealed class GovernancePolicyOptions
{
    /// <summary>The configuration section name for later binding by the API.</summary>
    public const string SectionName = "Governance";

    /// <summary>PRE-01 Gamma threshold. Approved default 1.10: the remaining budget must be more than 10% above the proposal cost.</summary>
    public double BudgetGammaThreshold { get; set; } = 1.10;

    /// <summary>PRE-01 estimation error. 0.00 because budget inputs are authoritative exact integers, so the ratio has no estimation error.</summary>
    public double BudgetDelta { get; set; } = 0.0;

    /// <summary>PRE-02 Gamma threshold. Approved default 1.10: available stock must be more than 10% above the requested quantity.</summary>
    public double StockGammaThreshold { get; set; } = 1.10;

    /// <summary>PRE-02 estimation error. 0.00 because stock and reservation inputs are authoritative exact integers.</summary>
    public double StockDelta { get; set; } = 0.0;

    /// <summary>
    /// Maximum age of supplier compliance evidence. Default 15 minutes: a suspension should reach a decision quickly, but one
    /// interactive procurement run (seconds to minutes) must not be rejected for the age of a status that rarely changes.
    /// </summary>
    public TimeSpan SupplierEvidenceMaxAge { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Maximum age of product relevance evidence. Default 15 minutes, for the same reason. The relevance evaluation is made at the
    /// gate, so in practice it is seconds old; the limit only guards against a stored or replayed answer.
    /// </summary>
    public TimeSpan RelevanceEvidenceMaxAge { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>
    /// Maximum age of the budget allocation. Default 24 hours: allocations are set per budget period (months or a year) and
    /// change rarely, so a day-old reading is still authoritative.
    /// </summary>
    public TimeSpan BudgetAllocationMaxAge { get; set; } = TimeSpan.FromHours(24);

    /// <summary>
    /// Maximum age of budget commitments. Default 5 minutes: every order that is submitted or approved changes the commitments,
    /// so they are the fastest-moving budget input and stale commitments overstate the remaining budget.
    /// </summary>
    public TimeSpan BudgetCommitmentMaxAge { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Maximum age of on-hand stock and reservation evidence. Default 5 minutes: reservations change with every order, and
    /// stale stock evidence overstates availability. Two evidence items are both held to this limit.
    /// </summary>
    public TimeSpan StockEvidenceMaxAge { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// How far in the future an observation time may be before it is rejected as invalid. Default 2 minutes: allows ordinary
    /// clock differences between the database host and this process without accepting evidence that claims to come from the future.
    /// </summary>
    public TimeSpan ClockSkewTolerance { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>The documented defaults.</summary>
    public static GovernancePolicyOptions Default => new();

    /// <summary>Returns every problem with the configuration. Empty means valid.</summary>
    public IReadOnlyList<string> Validate()
    {
        var problems = new List<string>();
        CheckThreshold(problems, nameof(BudgetGammaThreshold), BudgetGammaThreshold);
        CheckThreshold(problems, nameof(StockGammaThreshold), StockGammaThreshold);
        CheckDelta(problems, nameof(BudgetDelta), BudgetDelta);
        CheckDelta(problems, nameof(StockDelta), StockDelta);
        CheckAge(problems, nameof(SupplierEvidenceMaxAge), SupplierEvidenceMaxAge);
        CheckAge(problems, nameof(RelevanceEvidenceMaxAge), RelevanceEvidenceMaxAge);
        CheckAge(problems, nameof(BudgetAllocationMaxAge), BudgetAllocationMaxAge);
        CheckAge(problems, nameof(BudgetCommitmentMaxAge), BudgetCommitmentMaxAge);
        CheckAge(problems, nameof(StockEvidenceMaxAge), StockEvidenceMaxAge);

        if (ClockSkewTolerance < TimeSpan.Zero || ClockSkewTolerance > TimeSpan.FromHours(1))
        {
            problems.Add($"{nameof(ClockSkewTolerance)} must be between 0 and 1 hour.");
        }

        return problems;
    }

    /// <summary>Throws if the configuration is invalid. A bad configuration is a deployment error, not a policy decision.</summary>
    public void ThrowIfInvalid()
    {
        var problems = Validate();
        if (problems.Count > 0)
        {
            throw new ArgumentException("Invalid governance configuration: " + string.Join(" ", problems));
        }
    }

    private static void CheckThreshold(List<string> problems, string name, double value)
    {
        // A threshold below 1.0 would accept headroom below break-even, so it is refused.
        if (!double.IsFinite(value) || value < 1.0)
        {
            problems.Add($"{name} must be a finite number of at least 1.0 (was {value.ToString("R", CultureInfo.InvariantCulture)}).");
        }
    }

    private static void CheckDelta(List<string> problems, string name, double value)
    {
        if (!double.IsFinite(value) || value < 0.0)
        {
            problems.Add($"{name} must be a finite number of at least 0 (was {value.ToString("R", CultureInfo.InvariantCulture)}).");
        }
    }

    private static void CheckAge(List<string> problems, string name, TimeSpan value)
    {
        if (value <= TimeSpan.Zero || value > TimeSpan.FromDays(30))
        {
            problems.Add($"{name} must be greater than 0 and at most 30 days.");
        }
    }
}
