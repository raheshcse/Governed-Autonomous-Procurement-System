namespace Procurement.Governance.Models;

/// <summary>The overall governance decision for one proposal.</summary>
public enum GovernanceDecisionKind
{
    /// <summary>Every VSL gate allowed the proposal. This is a governance decision only; it does not execute or approve a purchase.</summary>
    Allowed,

    /// <summary>At least one gate denied the proposal, or could not be evaluated safely. An ordinary denial, not a Terminal State.</summary>
    Denied,

    /// <summary>VSL itself reported that an Invariant entered a Terminal State. No current governance condition is configured to do so.</summary>
    TerminalState,
}

/// <summary>Whether a governance condition is a VSL Invariant or a VSL PreNode (precondition).</summary>
public enum GovernanceConditionKind
{
    /// <summary>INV-01 to INV-04.</summary>
    Invariant,

    /// <summary>PRE-01 and PRE-02.</summary>
    Precondition,
}

/// <summary>
/// The result of one governance condition (one VSL gate).
/// <see cref="Passed"/> is decided by the VSL gate (it returned without denying) AND the policy having allowed. The policy supplies the explanation.
/// </summary>
/// <param name="SpecificationId">The VSL primitive name, for example "inv-01-supplier-eligibility".</param>
/// <param name="Code">The short code, for example "INV-01".</param>
/// <param name="Kind">Invariant or precondition.</param>
/// <param name="Passed">True only if the gate allowed and the policy allowed.</param>
/// <param name="Outcome">Allowed, Denied (valid evidence, rule not met) or InsufficientEvidence (missing, stale, invalid, or the gate could not be evaluated).</param>
/// <param name="VslReason">The reason the VSL gate gave when it denied; null when it allowed.</param>
/// <param name="Findings">Structured reasons from the policy. Empty only when the condition passed.</param>
/// <param name="Evidence">Plain deterministic facts the policy used.</param>
/// <param name="GammaHat">For preconditions, the Gamma the policy computed, when it could be computed.</param>
/// <param name="RequiredGammaHat">For preconditions, the value Gamma had to strictly exceed.</param>
/// <param name="TerminalStateName">The Terminal State VSL reported, if any. Null for every ordinary denial.</param>
/// <param name="DenialIdentityKey">The identity the VSL gate recorded on its denial (the adapter's identity, for example the MAF adapter's agent identity). Null when the gate allowed or gave none.</param>
public sealed record GovernanceConditionResult(
    string SpecificationId,
    string Code,
    GovernanceConditionKind Kind,
    bool Passed,
    PolicyOutcome Outcome,
    string? VslReason,
    IReadOnlyList<PolicyFinding> Findings,
    IReadOnlyDictionary<string, string> Evidence,
    double? GammaHat,
    double? RequiredGammaHat,
    string? TerminalStateName,
    string? DenialIdentityKey = null);

/// <summary>Whether one kind of evidence was obtained, and if not, why (provider failures are reported by exception type only).</summary>
public sealed record GovernanceEvidenceAvailability(string Name, bool Available, string? Reason);

/// <summary>
/// The structured, explainable result of evaluating one proposal against the activated VSL procurement specification.
/// It is an internal governance record: it is not an API response and it does not carry provider exception text.
/// </summary>
/// <param name="RunId">The proposal's run id (correlation), exactly as the proposal carried it. Null or blank means the proposal had no run id: that is
/// reported as a finding (<c>proposal.run_id_missing</c>, INV-04) and is never replaced by an invented identifier.</param>
/// <param name="ProductId">The proposed product.</param>
/// <param name="SupplierId">The proposed supplier.</param>
/// <param name="SpecificationName">The VSL specification name.</param>
/// <param name="SpecificationVersion">The VSL specification version.</param>
/// <param name="Kind">Allowed, Denied or TerminalState.</param>
/// <param name="Conditions">One result per governance condition, in evaluation order. All six are always evaluated.</param>
/// <param name="EvidenceAvailability">Provider availability for each evidence item.</param>
/// <param name="EvaluatedAt">The evaluation time the evidence freshness was judged against.</param>
/// <param name="SealedProposalHash">Audit fact (Phase 2): a plain copy of the hash taken when the proposal was sealed. Null when the proposal could not be sealed. It changes no decision.</param>
public sealed record GovernanceDecision(
    string? RunId,
    int ProductId,
    int SupplierId,
    string SpecificationName,
    string SpecificationVersion,
    GovernanceDecisionKind Kind,
    IReadOnlyList<GovernanceConditionResult> Conditions,
    IReadOnlyList<GovernanceEvidenceAvailability> EvidenceAvailability,
    DateTimeOffset EvaluatedAt,
    string? SealedProposalHash = null)
{
    /// <summary>True only when every condition passed and no Terminal State was reported.</summary>
    public bool IsAllowed => Kind == GovernanceDecisionKind.Allowed;

    /// <summary>The conditions that did not pass.</summary>
    public IEnumerable<GovernanceConditionResult> FailedConditions => Conditions.Where(c => !c.Passed);

    /// <summary>The Terminal State VSL reported, if any.</summary>
    public string? TerminalStateName => Conditions.Select(c => c.TerminalStateName).FirstOrDefault(n => n is not null);

    /// <summary>The result of one condition by its code ("INV-01" ... "PRE-02") or specification id.</summary>
    public GovernanceConditionResult Condition(string codeOrId) =>
        Conditions.Single(c => string.Equals(c.Code, codeOrId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(c.SpecificationId, codeOrId, StringComparison.Ordinal));
}
