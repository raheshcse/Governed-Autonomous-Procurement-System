namespace VslGovernanceDemo.Domain;

/// <summary>Deterministic, fictional inputs. No LLM, no network, no real supplier or customer data.</summary>
public static class DemoScenarios
{
    private const string ApprovedSupplier = "Northwind Safety Supplies (fictional)";
    private const string SuspendedSupplier = "Contoso Workwear (fictional)";

    /// <summary>Budget 1,000.00 NZD, total 800.00 NZD: Gamma = 1.25, above the 1.1 bar. Approved supplier. Should be allowed.</summary>
    public static ProcurementRequest Allowed() =>
        new("decision-allowed-001", "40 safety helmets", ApprovedSupplier, "Approved", Quantity: 40, UnitPriceCents: 2_000, BudgetCents: 100_000);

    /// <summary>Within budget, but only just: total 980.00 NZD of 1,000.00, Gamma = 1.02, below the 1.1 bar. The PreNode should deny.</summary>
    public static ProcurementRequest DeniedByPreNode() =>
        new("decision-denied-gamma-002", "49 safety helmets", ApprovedSupplier, "Approved", Quantity: 49, UnitPriceCents: 2_000, BudgetCents: 100_000);

    /// <summary>Plenty of budget headroom (Gamma = 1.25) but the supplier is suspended. The hard Invariant should deny.</summary>
    public static ProcurementRequest DeniedByInvariant() =>
        new("decision-denied-invariant-003", "40 safety helmets", SuspendedSupplier, "Suspended", Quantity: 40, UnitPriceCents: 2_000, BudgetCents: 100_000);
}
