using Procurement.Governance.Models;
using static Procurement.Governance.Policies.PolicySupport;

namespace Procurement.Governance.Policies;

/// <summary>
/// INV-04 Data validity. Governance must not decide on incomplete, invalid, inconsistent or stale evidence. This policy runs every
/// deterministic evidence check (proposal fields, supplier, relevance, budget and stock evidence: presence, metadata, freshness, identifiers,
/// currency, ranges, consistency) and reports ALL problems at once. Any problem is insufficient evidence: it fails closed and is never a
/// Terminal State. See <see cref="GovernancePolicyOptions"/> for the freshness rules.
/// </summary>
public sealed class DataValidityPolicy
{
    private readonly GovernancePolicyOptions _options;

    /// <summary>Creates the policy. The options are validated.</summary>
    public DataValidityPolicy(GovernancePolicyOptions options)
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
        var now = candidate.EvaluatedAt;
        var e = candidate.Evidence;

        var findings = new List<PolicyFinding>();
        findings.AddRange(EvidenceChecks.Proposal(p));
        findings.AddRange(EvidenceChecks.Supplier(p, e.Supplier, _options, now));
        findings.AddRange(EvidenceChecks.Relevance(p, e.Relevance, _options, now));
        findings.AddRange(EvidenceChecks.Budget(p, e.BudgetAllocation, e.BudgetCommitments, _options, now));
        findings.AddRange(EvidenceChecks.Stock(p, e.StockOnHand, e.StockReservations, _options, now));

        var facts = Map(
            ("runId", Text(p.RunId)),
            ("evaluatedAt", now.ToString("O", System.Globalization.CultureInfo.InvariantCulture)),
            ("findingCount", L(findings.Count)));

        return findings.Count == 0
            ? PolicyResult.Allow(GovernancePolicyNames.DataValidity, facts)
            : PolicyResult.Insufficient(GovernancePolicyNames.DataValidity, findings, facts);
    }
}
