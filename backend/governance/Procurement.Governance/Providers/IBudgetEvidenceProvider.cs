using Procurement.Governance.Models;

namespace Procurement.Governance.Providers;

/// <summary>
/// Supplies organisational budget evidence for PRE-01. Implemented later (Phase 6.3). Until a provider exists the collector reports
/// the evidence as unavailable and PRE-01 fails closed. The budget a user typed into a request is never organisational budget.
/// </summary>
public interface IBudgetEvidenceProvider
{
    /// <summary>The allocation for the cost centre in the budget period that contains <paramref name="asOf"/>. Null if there is none.</summary>
    Task<BudgetAllocationEvidence?> GetAllocationAsync(string costCentreCode, DateOnly asOf, CancellationToken cancellationToken);

    /// <summary>The existing commitments for the same cost centre and period. Null if they cannot be determined (never zero by default).</summary>
    Task<BudgetCommitmentEvidence?> GetCommitmentsAsync(string costCentreCode, DateOnly asOf, CancellationToken cancellationToken);
}
