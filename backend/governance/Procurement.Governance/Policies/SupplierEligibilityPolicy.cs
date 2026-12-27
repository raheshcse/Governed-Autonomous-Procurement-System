using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using static Procurement.Governance.Policies.PolicySupport;

namespace Procurement.Governance.Policies;

/// <summary>
/// INV-01 Supplier eligibility. Only an Approved supplier may take part in a governed proposal. The status comes from an independent
/// provider, never from the AI model. Pending, Suspended and Blocked are ordinary denials (they do not enter a Terminal State);
/// missing, stale, mismatched or unknown evidence fails closed as insufficient evidence.
/// </summary>
public sealed class SupplierEligibilityPolicy
{
    private readonly GovernancePolicyOptions _options;

    /// <summary>Creates the policy. The options are validated.</summary>
    public SupplierEligibilityPolicy(GovernancePolicyOptions options)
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
        var findings = EvidenceChecks.Supplier(p, candidate.Evidence.Supplier, _options, candidate.EvaluatedAt);
        var evidence = candidate.Evidence.Supplier.Value;

        var facts = Map(
            ("runId", Text(p.RunId)),
            ("supplierId", L(p.SupplierId)),
            ("productId", L(p.ProductId)),
            ("status", evidence is null ? "(missing)" : evidence.ComplianceStatus.ToString()));

        if (findings.Count > 0 || evidence is null)
        {
            return PolicyResult.Insufficient(GovernancePolicyNames.SupplierEligibility, findings, facts);
        }

        if (evidence.ComplianceStatus == SupplierComplianceStatus.Approved)
        {
            return PolicyResult.Allow(GovernancePolicyNames.SupplierEligibility, facts);
        }

        var denial = new List<PolicyFinding>
        {
            F("supplier.not_approved", $"Supplier {p.SupplierId} is {evidence.ComplianceStatus}; only Approved suppliers may be proposed."),
        };
        return PolicyResult.Deny(GovernancePolicyNames.SupplierEligibility, denial, facts);
    }
}
