using Procurement.Governance.Policies;
using SuperSemantics.Vsl;

namespace Procurement.Governance.Specifications;

/// <summary>The outcome of verifying a governance specification: which checks passed and which failed.</summary>
/// <param name="PassedChecks">Descriptions of the checks that passed.</param>
/// <param name="FailedChecks">Descriptions of the checks that failed.</param>
public sealed record SpecificationVerification(IReadOnlyList<string> PassedChecks, IReadOnlyList<string> FailedChecks)
{
    /// <summary>True only if there is at least one check and none failed.</summary>
    public bool IsVerified => FailedChecks.Count == 0 && PassedChecks.Count > 0;
}

/// <summary>
/// Actually verifies a governance specification before it may be bound and activated. This is what <see cref="Proofing"/> relies on:
/// <c>Proofing.Verified</c> is only ever set to true from a successful run of this verifier. It checks the specification's identity and authority,
/// that exactly the required invariants, PreNodes and reserved Terminal State exist, that no current invariant is attached to a Terminal State,
/// that the configured thresholds are the ones in the PreNodes, and, by running the gates, that they fail closed on a missing or wrongly typed candidate.
/// </summary>
public static class GovernanceSpecificationVerifier
{
    /// <summary>The name recorded in <see cref="Proofing.VerifiedAgainst"/>.</summary>
    public const string VerifierName = "ProcurementGovernanceSpecificationVerifier/2";

    private static readonly string[] RequiredInvariants =
    {
        GovernancePolicyNames.SupplierEligibility,
        GovernancePolicyNames.ProductRelevance,
        GovernancePolicyNames.ProposalIntegrity,
        GovernancePolicyNames.DataValidity,
    };

    private static readonly string[] RequiredPreNodes =
    {
        GovernancePolicyNames.BudgetHeadroom,
        GovernancePolicyNames.StockHeadroom,
    };

    /// <summary>Runs every check against the specification.</summary>
    public static async Task<SpecificationVerification> VerifyAsync(Specification specification, GovernancePolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(specification);
        ArgumentNullException.ThrowIfNull(options);

        var passed = new List<string>();
        var failed = new List<string>();

        void Check(bool condition, string description) => (condition ? passed : failed).Add(description);

        Check(specification.Name == ProcurementGovernanceSpecification.Name, "Specification name is 'Procurement Governance Specification'.");
        Check(specification.Version == ProcurementGovernanceSpecification.SpecificationVersion, $"Specification version is {ProcurementGovernanceSpecification.SpecificationVersion}.");
        Check(
            specification.ApprovedBy.Name == ProcurementGovernanceSpecification.AuthorityName
            && specification.ApprovedBy.EscalationContact == ProcurementGovernanceSpecification.EscalationRole,
            "Authority is 'Procurement Governance Authority' with escalation role 'Procurement Compliance Owner'.");

        var invariantNames = specification.Invariants.Select(i => i.Name).ToArray();
        Check(
            invariantNames.Length == RequiredInvariants.Length && RequiredInvariants.All(n => invariantNames.Count(x => x == n) == 1),
            "Exactly the four invariants INV-01 to INV-04 are present, each once.");

        var preNodeNames = specification.PreNodes.Select(n => n.Name).ToArray();
        Check(
            preNodeNames.Length == RequiredPreNodes.Length && RequiredPreNodes.All(n => preNodeNames.Count(x => x == n) == 1),
            "Exactly the two PreNodes PRE-01 and PRE-02 are present, each once.");

        var halt = specification.TerminalStates.SingleOrDefault(t => t.Name == GovernancePolicyNames.ProposalIntegrityHalt);
        Check(
            specification.TerminalStates.Count == 1 && halt is not null,
            "Exactly one Terminal State, 'proposal-integrity-halt', is defined.");
        Check(
            halt is not null && halt.RequiresHumanAuthorisedTransition,
            "The reserved Terminal State requires a human-authorised transition.");

        Check(
            specification.Invariants.All(i => i.OnViolation is null),
            "No Phase 6.2 invariant (INV-01 to INV-04) enters a Terminal State on violation.");
        Check(specification.Invariants.All(i => i.CannotBeBypassed), "No invariant can be bypassed.");

        var budgetNode = specification.PreNodes.FirstOrDefault(n => n.Name == GovernancePolicyNames.BudgetHeadroom);
        var stockNode = specification.PreNodes.FirstOrDefault(n => n.Name == GovernancePolicyNames.StockHeadroom);
        Check(budgetNode is not null && budgetNode.GammaThreshold == options.BudgetGammaThreshold, "PRE-01 uses the configured budget Gamma threshold.");
        Check(stockNode is not null && stockNode.GammaThreshold == options.StockGammaThreshold, "PRE-02 uses the configured stock Gamma threshold.");

        // Behavioural check: every gate must fail closed when given no candidate or the wrong kind of object.
        var invariantsFailClosed = true;
        foreach (var invariant in specification.Invariants)
        {
            if (await invariant.Rule(null).ConfigureAwait(false) || await invariant.Rule(new object()).ConfigureAwait(false))
            {
                invariantsFailClosed = false;
            }
        }

        Check(invariantsFailClosed, "Every invariant rejects a missing or wrongly typed candidate.");

        var preNodesFailClosed = true;
        foreach (var node in specification.PreNodes)
        {
            var missing = await node.Monitor(null).ConfigureAwait(false);
            var wrongType = await node.Monitor(new object()).ConfigureAwait(false);
            if (missing.Sufficient(node.GammaThreshold) || wrongType.Sufficient(node.GammaThreshold))
            {
                preNodesFailClosed = false;
            }
        }

        Check(preNodesFailClosed, "Every PreNode reports insufficient Gamma for a missing or wrongly typed candidate.");

        return new SpecificationVerification(passed, failed);
    }
}
