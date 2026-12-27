using Procurement.Core.Domain;
using Procurement.Governance.Models;
using SuperSemantics.Vsl;
using static Procurement.Governance.Policies.PolicySupport;

namespace Procurement.Governance.Policies;

/// <summary>
/// PRE-01 Budget headroom (a VSL PreNode).
///   Remaining Budget = Allocated Budget - Existing Commitments
///   Gamma Budget     = Remaining Budget / Validated Proposal Cost
/// All money is whole NZD cents (long). The user's request budget is never used: only the organisational allocation and commitments evidence
/// for the proposal's cost centre and the current budget period. Unknown commitments are not zero. Missing, stale, mismatched or out-of-range
/// evidence, and zero or negative cost, fail closed as insufficient evidence. The Gamma value is a plain deterministic division, and the
/// accept/deny decision is made by the VSL <see cref="GammaEstimate.Sufficient"/> rule: GammaHat must be strictly greater than max(threshold, 1 + delta).
/// </summary>
public sealed class BudgetHeadroomPolicy
{
    private readonly GovernancePolicyOptions _options;

    /// <summary>Creates the policy. The options are validated.</summary>
    public BudgetHeadroomPolicy(GovernancePolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ThrowIfInvalid();
        _options = options;
    }

    /// <summary>Evaluates the candidate. Deterministic; does no I/O.</summary>
    public PolicyResult Evaluate(GovernanceCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var p = candidate.Proposal;
        var bundle = candidate.Evidence;
        var required = new GammaEstimate(0.0, _options.BudgetDelta).RequiredGammaHat(_options.BudgetGammaThreshold);

        var findings = EvidenceChecks.Budget(p, bundle.BudgetAllocation, bundle.BudgetCommitments, _options, candidate.EvaluatedAt);
        if (!string.Equals(p.Currency, Currency.Code, StringComparison.Ordinal))
        {
            findings.Add(F("budget.currency_invalid", $"The proposal currency must be {Currency.Code} (was {Text(p.Currency)}); no conversion is done."));
        }

        if (p.TotalCents is not { } cost)
        {
            findings.Add(F("budget.cost_missing", "The validated proposal cost is missing."));
        }
        else if (cost <= 0)
        {
            findings.Add(F("budget.cost_not_positive", "The validated proposal cost must be greater than zero."));
        }
        else if (cost > GammaCalculator.MaxSafeInteger)
        {
            findings.Add(F("budget.cost_out_of_range", "The validated proposal cost is too large to be handled exactly."));
        }

        var allocation = bundle.BudgetAllocation.Value;
        var commitments = bundle.BudgetCommitments.Value;
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["runId"] = Text(p.RunId),
            ["costCentre"] = Text(p.CostCentreCode),
            ["proposalCostCents"] = p.TotalCents is { } c ? L(c) : "(missing)",
            ["allocatedCents"] = allocation?.AllocatedCents is { } al ? L(al) : "(missing)",
            ["committedCents"] = commitments?.CommittedCents is { } co ? L(co) : "(missing)",
            ["thresholdConfigured"] = D(_options.BudgetGammaThreshold),
            ["delta"] = D(_options.BudgetDelta),
            ["requiredGammaHat"] = D(required),
        };

        if (findings.Count > 0
            || allocation?.AllocatedCents is not { } allocated
            || commitments?.CommittedCents is not { } committed
            || p.TotalCents is not { } proposalCost)
        {
            return PolicyResult.Insufficient(GovernancePolicyNames.BudgetHeadroom, findings, facts);
        }

        long remaining;
        try
        {
            remaining = checked(allocated - committed);
        }
        catch (OverflowException)
        {
            return PolicyResult.Insufficient(
                GovernancePolicyNames.BudgetHeadroom,
                new List<PolicyFinding> { F("budget.arithmetic_overflow", "The remaining budget could not be calculated without overflow.") },
                facts);
        }

        facts["remainingBudgetCents"] = L(remaining);

        if (remaining <= 0)
        {
            facts["gammaHat"] = D(0.0);
            return PolicyResult.Deny(
                GovernancePolicyNames.BudgetHeadroom,
                new List<PolicyFinding> { F("budget.no_remaining_budget", $"There is no remaining budget: allocated {L(allocated)} cents, already committed {L(committed)} cents.") },
                facts,
                gammaHat: 0.0,
                requiredGammaHat: required);
        }

        var gamma = GammaCalculator.Ratio(remaining, proposalCost);
        if (gamma is not { } gammaHat)
        {
            return PolicyResult.Insufficient(
                GovernancePolicyNames.BudgetHeadroom,
                new List<PolicyFinding> { F("budget.gamma_not_computable", "The budget Gamma could not be calculated from the evidence.") },
                facts);
        }

        facts["gammaHat"] = D(gammaHat);
        var estimate = new GammaEstimate(gammaHat, _options.BudgetDelta);
        if (estimate.Sufficient(_options.BudgetGammaThreshold))
        {
            return PolicyResult.Allow(GovernancePolicyNames.BudgetHeadroom, facts, gammaHat, required);
        }

        return PolicyResult.Deny(
            GovernancePolicyNames.BudgetHeadroom,
            new List<PolicyFinding>
            {
                F("budget.insufficient_headroom", $"Budget headroom {D(gammaHat)} (remaining {L(remaining)} cents / cost {L(proposalCost)} cents) must be greater than {D(required)}."),
            },
            facts,
            gammaHat,
            required);
    }
}
