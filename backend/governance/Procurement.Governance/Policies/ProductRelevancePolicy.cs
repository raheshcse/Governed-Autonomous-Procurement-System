using Procurement.Governance.Models;
using static Procurement.Governance.Policies.PolicySupport;

namespace Procurement.Governance.Policies;

/// <summary>
/// INV-02 Product relevance. Every proposed product must satisfy the original validated request. This policy contains NO relevance rules:
/// the verdict comes from the existing deterministic Phase 5 rules, reached through <c>IProductRelevanceEvaluator</c>. What this policy adds is
/// the governance check on that evidence: it must exist, be fresh, and be correlated with this run, this product and this request item.
/// Missing, uncorrelated or stale evidence fails closed; an irrelevant product is denied.
/// </summary>
public sealed class ProductRelevancePolicy
{
    private readonly GovernancePolicyOptions _options;

    /// <summary>Creates the policy. The options are validated.</summary>
    public ProductRelevancePolicy(GovernancePolicyOptions options)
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
        var findings = EvidenceChecks.Relevance(p, candidate.Evidence.Relevance, _options, candidate.EvaluatedAt);
        if (string.IsNullOrWhiteSpace(p.ItemDescription))
        {
            findings.Add(F("relevance.request_item_missing", "The original validated request does not say what item was wanted, so relevance cannot be judged."));
        }

        var evidence = candidate.Evidence.Relevance.Value;
        var facts = Map(
            ("runId", Text(p.RunId)),
            ("productId", L(p.ProductId)),
            ("originalRequestItem", Text(p.ItemDescription)),
            ("evaluator", evidence?.Metadata?.Source ?? "(missing)"),
            ("evaluatorMessage", evidence?.Message ?? "(none)"));

        if (findings.Count > 0 || evidence is null)
        {
            return PolicyResult.Insufficient(GovernancePolicyNames.ProductRelevance, findings, facts);
        }

        if (evidence.IsRelevant)
        {
            return PolicyResult.Allow(GovernancePolicyNames.ProductRelevance, facts);
        }

        var denial = new List<PolicyFinding>
        {
            F("relevance.not_relevant", $"Product {p.ProductId} does not satisfy the original request \"{p.ItemDescription}\": {evidence.Message ?? "no explanation given"}"),
        };
        return PolicyResult.Deny(GovernancePolicyNames.ProductRelevance, denial, facts);
    }
}
