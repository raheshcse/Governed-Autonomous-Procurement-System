using Procurement.Governance.Models;
using static Procurement.Governance.Policies.PolicySupport;

namespace Procurement.Governance.Policies;

/// <summary>
/// INV-03 Proposal integrity. The proposal is hashed (SHA-256 of its canonical form) when evaluation starts; at the gate it is hashed again
/// and compared. Any integrity failure is denied with structured findings and evidence. A mismatch establishes that canonical content differs;
/// it does not establish intent and does not enter a Terminal State. A proposal with changed content requires a new seal and governance decision.
/// </summary>
public sealed class ProposalIntegrityPolicy
{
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
            ("canonicalVersion", L(ProposalCanonicalizer.Version)));

        if (findings.Count > 0)
        {
            return PolicyResult.Deny(GovernancePolicyNames.ProposalIntegrity, findings, facts);
        }

        return PolicyResult.Allow(GovernancePolicyNames.ProposalIntegrity, facts);
    }
}
