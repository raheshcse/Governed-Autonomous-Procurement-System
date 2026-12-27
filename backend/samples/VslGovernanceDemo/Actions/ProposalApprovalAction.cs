using VslGovernanceDemo.Domain;

namespace VslGovernanceDemo.Actions;

/// <summary>
/// The protected action. It only RECORDS, in memory, that a proposal was approved.
/// It never creates or submits a purchase order and never contacts a supplier.
/// It exists so the tests can prove whether a denied decision reached it.
/// </summary>
public sealed class ProposalApprovalAction
{
    private readonly List<string> _executedDecisionIds = new();

    /// <summary>Decision ids for which the action actually ran.</summary>
    public IReadOnlyList<string> ExecutedDecisionIds => _executedDecisionIds;

    /// <summary>How many times the action ran.</summary>
    public int ExecutionCount => _executedDecisionIds.Count;

    /// <summary>Performs the (simulated) approval. Only <c>GovernedProcurementRunner</c> calls this, and only after every gate allowed.</summary>
    public void Execute(ProcurementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        _executedDecisionIds.Add(request.DecisionId);
    }
}
