using SuperSemantics.Vsl;

namespace VslGovernanceDemo.Governance;

/// <summary>What happened to one decision, plus the ledger evidence for it.</summary>
/// <param name="Allowed">True only if every gate allowed.</param>
/// <param name="ActionExecuted">True only if the protected action actually ran. Always false when <paramref name="Allowed"/> is false.</param>
/// <param name="DeniedBy">The name of the gate that denied, or null.</param>
/// <param name="Enforcement">What the LEDGER says about gate-before-action order for this decision. Computed by VSL from record order.</param>
/// <param name="LedgerIntact">Whether the whole hash chain re-computes correctly. This does not prove the procurement action was correct.</param>
/// <param name="Evidence">This decision's ledger entries, in order.</param>
public sealed record GovernanceOutcome(
    string DecisionId,
    bool Allowed,
    bool ActionExecuted,
    string? DeniedBy,
    string? Reason,
    string? TerminalStateName,
    Enforcement Enforcement,
    bool LedgerIntact,
    IReadOnlyList<LedgerEntry> Evidence);
