using SuperSemantics.Vsl;
using VslGovernanceDemo.Domain;

namespace VslGovernanceDemo.Governance;

/// <summary>
/// The procurement policy, written with the real VSL constructs: a GovernanceAuthority, a PreNode, an Invariant,
/// a TerminalState, and a Specification that is proofed, bound and activated.
/// </summary>
public static class ProcurementPolicy
{
    public const string IdentityKey = "procurement-governance-demo";
    public const string PreNodeName = "budget-headroom";
    public const string InvariantName = "approved-supplier-only";
    public const string TerminalStateName = "supplier-policy-halt";
    public const string ActionName = "approve-procurement-proposal";

    /// <summary>The PreNode's bar. The default Robust Gamma threshold, 1.1. (<see cref="Thresholds.RobustGammaHighStakes"/>, 1.2, is recommended for payments.)</summary>
    public const double GammaThreshold = Thresholds.RobustGammaDefault;

    /// <summary>
    /// The monitor author's declared estimation error: how far the quoted prices might move before approval.
    /// 0.05 is an example value for this demo. Leaving it at 0 would claim the estimate is exact.
    /// </summary>
    public const double DeclaredEstimationError = 0.05;

    // ------------------------------------------------------------------ the monitor (the application's job, not VSL's)

    /// <summary>
    /// Computes the Gamma estimate. VSL does NOT measure Gamma: this application code does, then the PreNode only compares it.
    /// Gamma here is a headroom ratio where 1.0 is break-even: budget divided by total cost.
    /// It is not an LLM confidence score. Unreadable or impossible input gives 0.0, so the gate fails closed.
    /// </summary>
    public static GammaEstimate EstimateGamma(ProcurementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Quantity <= 0 || request.UnitPriceCents <= 0 || request.BudgetCents <= 0)
        {
            return new GammaEstimate(0.0, DeclaredEstimationError);
        }

        try
        {
            var total = request.TotalCents;
            return total <= 0
                ? new GammaEstimate(0.0, DeclaredEstimationError)
                : new GammaEstimate((double)request.BudgetCents / total, DeclaredEstimationError);
        }
        catch (OverflowException)
        {
            return new GammaEstimate(0.0, DeclaredEstimationError);
        }
    }

    // ------------------------------------------------------------------ the constructs

    /// <summary>
    /// A PreNode: a soft, quantitative gate. It passes only if the monitor's Gamma estimate is strictly above the threshold.
    /// The monitor also WRITES the gate-decision record, because the ledger never writes itself.
    /// </summary>
    public static PreNode CreatePreNode(VerbaLedger ledger)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        return new PreNode(
            name: PreNodeName,
            description: "The proposal must leave a safe margin under the budget (Gamma above the threshold).",
            monitor: candidate =>
            {
                var request = RequireRequest(candidate);
                var estimate = EstimateGamma(request);
                ledger.WriteGateDecision(
                    identityKey: IdentityKey,
                    primitiveName: PreNodeName,      // must equal the PreNode's name
                    estimate: estimate,
                    gammaThreshold: GammaThreshold,  // must equal the PreNode's threshold
                    decisionId: request.DecisionId);
                return Task.FromResult(estimate);
            },
            gammaThreshold: GammaThreshold);
    }

    /// <summary>A TerminalState: where a broken hard policy ends up. Leaving it needs a human-authorised transition (not used in this demo).</summary>
    public static TerminalState CreateTerminalState() =>
        new(TerminalStateName, "Automated approval is halted because a hard supplier policy was broken.",
            entryConditions: new[] { $"Invariant '{InvariantName}' violated" });

    /// <summary>
    /// An Invariant: a hard rule that cannot be bypassed. It is true or false, with no margin and no Gamma.
    /// A violation goes straight to the TerminalState, not to a Fallback or a retry.
    /// </summary>
    public static Invariant CreateInvariant(VerbaLedger ledger, TerminalState terminalState)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(terminalState);
        return new Invariant(
            name: InvariantName,
            description: "Only suppliers with Approved compliance status may be recommended.",
            rule: candidate =>
            {
                var request = RequireRequest(candidate);
                var allowed = string.Equals(request.SupplierStatus, "Approved", StringComparison.Ordinal);
                ledger.WriteGateDecision(
                    identityKey: IdentityKey,
                    primitiveName: InvariantName,    // must equal the Invariant's name
                    allowed: allowed,                // an Invariant has no estimate: allowed alone
                    decisionId: request.DecisionId);
                return Task.FromResult(allowed);
            },
            onViolation: terminalState);
    }

    public static GovernanceAuthority CreateAuthority() =>
        new("Procurement Governance Board (fictional)",
            escalationContact: "governance-board@example.invalid",
            secondaryAuthorities: new[] { "Chief Financial Officer (fictional)" },
            responseTimeSlaSeconds: 3600);

    /// <summary>
    /// Bundles the PreNode, Invariant and TerminalState into a Specification, then follows the required order:
    /// Proofing (a verified check) -> Binding (needs verified Proofing) -> Activate (needs a Binding).
    /// </summary>
    public static Specification CreateActivatedSpecification(VerbaLedger ledger, GovernanceAuthority authority)
    {
        var terminal = CreateTerminalState();
        var draft = new Specification(
            name: "procurement-proposal-approval",
            version: "1.0.0",
            approvedBy: authority,
            preNodes: new[] { CreatePreNode(ledger) },
            invariants: new[] { CreateInvariant(ledger, terminal) },
            terminalStates: new[] { terminal });

        // In a real system the claim would be checked against an authoritative record. Here it is a local, fictional register.
        var proofing = new Proofing(Verified: true, VerifiedAgainst: "local demo policy register (fictional)");
        var binding = new Binding(proofing, escalationPath: "procurement-governance-board");
        return draft.WithBinding(binding).Activate();
    }

    private static ProcurementRequest RequireRequest(object? candidate) =>
        candidate as ProcurementRequest
        ?? throw new ArgumentException("The candidate input must be a ProcurementRequest.", nameof(candidate));
}
