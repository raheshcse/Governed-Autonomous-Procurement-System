using Procurement.Governance.Models;

namespace Procurement.Governance.Providers;

/// <summary>
/// Says whether a proposal was already used for a purchase order (INV-03: one proposal, one order). Without a provider the use is unknown and INV-03 fails closed.
/// </summary>
public interface IProposalUseEvidenceProvider
{
    /// <summary>The orders made from this proposal, without the order that is being evaluated now.</summary>
    Task<ProposalUseEvidence?> GetUseAsync(string proposalId, CancellationToken cancellationToken);
}
