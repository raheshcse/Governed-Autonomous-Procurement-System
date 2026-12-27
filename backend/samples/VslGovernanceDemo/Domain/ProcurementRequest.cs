namespace VslGovernanceDemo.Domain;

/// <summary>
/// A procurement proposal waiting for approval. Fictional, locally generated data only.
/// Money is held as integer cents in NZD, like the main procurement application.
/// </summary>
/// <param name="DecisionId">One id shared by every ledger record that belongs to this decision (gate records and the action record).</param>
public sealed record ProcurementRequest(
    string DecisionId,
    string Description,
    string SupplierName,
    string SupplierStatus,
    int Quantity,
    long UnitPriceCents,
    long BudgetCents)
{
    /// <summary>Quantity times unit price, in cents. Throws <see cref="OverflowException"/> rather than wrapping around.</summary>
    public long TotalCents => checked(UnitPriceCents * Quantity);
}
