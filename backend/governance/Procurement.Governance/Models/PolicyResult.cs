namespace Procurement.Governance.Models;

/// <summary>The result of evaluating one governance policy. Anything other than <see cref="Allowed"/> must stop the protected action.</summary>
public enum PolicyOutcome
{
    /// <summary>The evidence is valid and the policy is satisfied.</summary>
    Allowed,

    /// <summary>The evidence is valid and the policy is NOT satisfied (for example an unapproved supplier, or too little budget headroom).</summary>
    Denied,

    /// <summary>The policy could not be evaluated because evidence was missing, stale, invalid or inconsistent. This fails closed: it is never an approval.</summary>
    InsufficientEvidence,
}

/// <summary>One reason behind a policy result. <see cref="Code"/> is stable and machine-readable; <see cref="Message"/> is for people.</summary>
public sealed record PolicyFinding(string Code, string Message);

/// <summary>
/// The structured outcome of one policy: what was decided, why, and the evidence that was used.
/// Ordinary denials are returned as results, never thrown as exceptions.
/// </summary>
/// <param name="PolicyId">The name of the governance gate that produced this result (matches the VSL primitive name).</param>
/// <param name="Outcome">Allowed, Denied or InsufficientEvidence.</param>
/// <param name="Findings">The reasons. Empty only when the policy is allowed.</param>
/// <param name="Evidence">Plain, deterministic facts used for the decision (identifiers, amounts, hashes), for audit evidence.</param>
/// <param name="GammaHat">For PreNodes: the deterministic headroom ratio that was computed, when it could be computed.</param>
/// <param name="RequiredGammaHat">For PreNodes: the value GammaHat had to strictly exceed, max(threshold, 1 + delta).</param>
/// <param name="TerminalState">Set only when an explicitly governed decision enters a VSL Terminal State; Phase 6.2 policies do not assign one.</param>
public sealed record PolicyResult(
    string PolicyId,
    PolicyOutcome Outcome,
    IReadOnlyList<PolicyFinding> Findings,
    IReadOnlyDictionary<string, string> Evidence,
    double? GammaHat = null,
    double? RequiredGammaHat = null,
    string? TerminalState = null)
{
    /// <summary>True only for <see cref="PolicyOutcome.Allowed"/>.</summary>
    public bool IsAllowed => Outcome == PolicyOutcome.Allowed;

    /// <summary>True if any finding has this code.</summary>
    public bool HasFinding(string code) => Findings.Any(f => string.Equals(f.Code, code, StringComparison.Ordinal));

    /// <summary>The policy is satisfied.</summary>
    public static PolicyResult Allow(string policyId, IReadOnlyDictionary<string, string> evidence, double? gammaHat = null, double? requiredGammaHat = null) =>
        new(policyId, PolicyOutcome.Allowed, Array.Empty<PolicyFinding>(), evidence, gammaHat, requiredGammaHat);

    /// <summary>The policy is not satisfied, on valid evidence.</summary>
    public static PolicyResult Deny(
        string policyId,
        IReadOnlyList<PolicyFinding> findings,
        IReadOnlyDictionary<string, string> evidence,
        double? gammaHat = null,
        double? requiredGammaHat = null,
        string? terminalState = null) =>
        new(policyId, PolicyOutcome.Denied, findings, evidence, gammaHat, requiredGammaHat, terminalState);

    /// <summary>The policy could not be evaluated safely (missing, stale, invalid or inconsistent evidence).</summary>
    public static PolicyResult Insufficient(string policyId, IReadOnlyList<PolicyFinding> findings, IReadOnlyDictionary<string, string> evidence) =>
        new(policyId, PolicyOutcome.InsufficientEvidence, findings, evidence);
}
