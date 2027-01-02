namespace Procurement.Api.Agent;

/// <summary>What the check of the cost centre's budget (PRE-01) said about a recommendation.</summary>
public enum OrganisationalBudgetStatus
{
    /// <summary>PRE-01 passed: enough of the cost centre's budget is left.</summary>
    WithinBudget,

    /// <summary>PRE-01 was checked with reliable figures and not enough is left.</summary>
    NotWithinBudget,

    /// <summary>There is no reliable budget figure for the cost centre. That never counts as enough.</summary>
    BudgetUnknown,

    /// <summary>The person has several cost centres (or none) and did not choose one. It is not guessed.</summary>
    CostCentreNeeded,

    /// <summary>Governance could not be run, so the budget was not checked.</summary>
    NotChecked,
}

/// <summary>
/// The organisational budget result beside a recommendation. It repeats what governance decided about PRE-01 and calculates nothing: the same policy, evidence and thresholds are
/// used again when the order is submitted, approved and executed. It names no amounts, because a Requester is not shown the budget itself (an Approver and an Auditor see it on the order).
/// </summary>
public sealed record OrganisationalBudgetCheck(
    OrganisationalBudgetStatus Status, string? CostCentreCode, string? Department, bool CostCentreResolvedAutomatically, double? Gamma, double? RequiredGamma, string Message)
{
    internal const string BudgetCondition = "PRE-01";

    public static OrganisationalBudgetCheck From(ProposalGovernanceSummary? governance, string? costCentreCode, string? department, bool resolvedAutomatically)
    {
        if (string.IsNullOrWhiteSpace(costCentreCode))
        {
            return new(OrganisationalBudgetStatus.CostCentreNeeded, null, null, false, null, null,
                "Choose the cost centre that pays. Without one, no budget can be checked and the recommendation is not cleared.");
        }

        var place = department is null ? $"cost centre {costCentreCode}" : $"cost centre {costCentreCode} ({department})";
        var condition = governance is { Evaluated: true } ? governance.Conditions.SingleOrDefault(c => c.Code == BudgetCondition) : null;
        var (status, message) = condition switch
        {
            null => (OrganisationalBudgetStatus.NotChecked, $"The budget of {place} could not be checked."),
            { Passed: true } => (OrganisationalBudgetStatus.WithinBudget, $"The remaining budget of {place} covers this purchase. It is checked again when you submit the order."),
            { Outcome: nameof(Procurement.Governance.Models.PolicyOutcome.Denied) } => (OrganisationalBudgetStatus.NotWithinBudget, $"The remaining budget of {place} is not enough for this purchase."),
            _ => (OrganisationalBudgetStatus.BudgetUnknown, $"There is no reliable budget figure for {place}, so the purchase is not cleared."),
        };
        return new(status, costCentreCode, department, resolvedAutomatically, condition?.Gamma, condition?.RequiredGamma, message);
    }
}
