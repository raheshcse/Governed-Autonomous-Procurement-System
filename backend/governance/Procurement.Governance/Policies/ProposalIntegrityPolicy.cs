using Procurement.Governance.Models;
using static Procurement.Governance.Policies.PolicySupport;

namespace Procurement.Governance.Policies;

/// <summary>
/// INV-03 Proposal integrity. The proposal is hashed (SHA-256 of its canonical form) when evaluation starts; at the gate it is hashed again
/// and compared. Any integrity failure is denied with structured findings and evidence. A mismatch establishes that canonical content differs;
/// it does not establish intent and does not enter a Terminal State. A proposal with changed content requires a new seal and governance decision.
///
/// It is also the duplicate rule: one proposal may be used for ONE purchase order. The identity is the id of the saved recommendation and nothing else. The same product,
/// supplier, quantity, purpose, cost centre or requester in ANOTHER recommendation is not a duplicate here. An order counts whatever its status, also when it was
/// rejected or cancelled. If the use cannot be established, the condition fails closed. This explains and records a duplicate; what makes a second order impossible is
/// the unique index on the order's recommendation id.
/// </summary>
public sealed class ProposalIntegrityPolicy
{
    /// <summary>The finding for a proposal that already has an order.</summary>
    public const string AlreadyOrdered = "integrity.proposal_already_ordered";

    /// <summary>The use is read during the evaluation itself, so older evidence belongs to something else.</summary>
    private static readonly TimeSpan UseMaxAge = TimeSpan.FromMinutes(5);

    /// <summary>Evaluates the candidate. Deterministic; does no I/O.</summary>
    public PolicyResult Evaluate(GovernanceCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var seal = candidate.Sealed;
        var findings = new List<PolicyFinding>();
        string currentHash = "(not computed)";

        if (!ProposalHasher.IsWellFormed(seal.Hash))
        {
            findings.Add(F("integrity.seal_malformed", "The proposal has no usable integrity hash, so its content cannot be shown to be unchanged."));
        }
        else
        {
            try
            {
                var sealedContentHash = ProposalHasher.Compute(seal.Proposal);
                currentHash = ProposalHasher.Compute(candidate.Proposal);

                if (!ProposalHasher.AreEqual(sealedContentHash, seal.Hash!))
                {
                    findings.Add(F("integrity.seal_inconsistent", "The sealed proposal does not match its own hash."));
                }

                if (!ProposalHasher.AreEqual(currentHash, seal.Hash!))
                {
                    findings.Add(F("integrity.hash_mismatch", "The proposal content changed after it was sealed. A modified proposal needs a new governance decision."));
                }
            }
            catch (ArgumentException)
            {
                findings.Add(F("integrity.canonicalisation_failed", "The proposal content could not be represented canonically (invalid text)."));
            }
        }

        var facts = Map(
            ("runId", Text(candidate.Proposal.RunId)),
            ("sealedHash", seal.Hash ?? "(missing)"),
            ("currentHash", currentHash),
            ("canonicalVersion", L(ProposalCanonicalizer.Version)),
            ("otherOrders", OtherOrders(candidate) is { } others ? string.Join(',', others) : "(missing)"));

        if (OtherOrders(candidate) is not { } used)
        {
            var unknown = F("integrity.proposal_use_unknown", "It could not be checked whether this proposal already has a purchase order.");
            return findings.Count > 0
                ? PolicyResult.Deny(GovernancePolicyNames.ProposalIntegrity, [.. findings, unknown], facts)
                : PolicyResult.Insufficient(GovernancePolicyNames.ProposalIntegrity, [unknown], facts);
        }

        if (used.Count > 0)
        {
            findings.Add(F(AlreadyOrdered, $"This recommendation was already submitted as {string.Join(", ", used)}. One recommendation can become one purchase order only."));
        }

        if (findings.Count > 0)
        {
            return PolicyResult.Deny(GovernancePolicyNames.ProposalIntegrity, findings, facts);
        }

        return PolicyResult.Allow(GovernancePolicyNames.ProposalIntegrity, facts);
    }

    /// <summary>The other orders of exactly this proposal, or null when the evidence is missing, old, or about another proposal.</summary>
    private static IReadOnlyList<string>? OtherOrders(GovernanceCandidate candidate) =>
        candidate.Evidence.ProposalUse.Value is { Metadata: { ObservedAt: { } observed, Source.Length: > 0 }, OtherOrderNumbers: { } orders } use
            && !string.IsNullOrWhiteSpace(use.ProposalId)
            && string.Equals(use.ProposalId, candidate.Proposal.RunId, StringComparison.Ordinal)
            && (candidate.EvaluatedAt - observed).Duration() <= UseMaxAge
            ? orders
            : null;
}
