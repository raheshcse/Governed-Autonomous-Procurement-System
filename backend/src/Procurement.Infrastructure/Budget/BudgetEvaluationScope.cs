namespace Procurement.Infrastructure.Budget;

/// <summary>
/// Set for one request only, by the order workflow, when it checks an order again that already holds a budget commitment: that order's own commitment is then left out of the
/// committed total. Nothing else can be left out, and no request body reaches this value.
/// </summary>
public sealed class BudgetEvaluationScope
{
    public int? ExcludedOrderId { get; set; }
}
