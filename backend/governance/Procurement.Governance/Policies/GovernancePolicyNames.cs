namespace Procurement.Governance.Policies;

/// <summary>
/// The names of the governance gates. They are the VSL primitive names, so a ledger record can be linked back to the gate in code.
/// </summary>
public static class GovernancePolicyNames
{
    /// <summary>INV-01: only approved suppliers.</summary>
    public const string SupplierEligibility = "inv-01-supplier-eligibility";

    /// <summary>INV-02: the product satisfies the original request.</summary>
    public const string ProductRelevance = "inv-02-product-relevance";

    /// <summary>INV-03: the proposal content has not changed.</summary>
    public const string ProposalIntegrity = "inv-03-proposal-integrity";

    /// <summary>INV-04: the evidence is complete, valid, consistent and fresh.</summary>
    public const string DataValidity = "inv-04-data-validity";

    /// <summary>PRE-01: enough remaining organisational budget.</summary>
    public const string BudgetHeadroom = "pre-01-budget-headroom";

    /// <summary>PRE-02: enough supplier-specific stock.</summary>
    public const string StockHeadroom = "pre-02-stock-headroom";

    /// <summary>The reserved VSL Terminal State identifier; no Phase 6.2 policy enters it.</summary>
    public const string ProposalIntegrityHalt = "proposal-integrity-halt";
}
