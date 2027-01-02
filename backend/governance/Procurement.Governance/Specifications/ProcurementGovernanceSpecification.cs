using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using SuperSemantics.Vsl;

namespace Procurement.Governance.Specifications;

/// <summary>
/// Builds the VSL <see cref="Specification"/> for procurement governance from the policies: four Invariants (INV-01 to INV-04), two PreNodes
/// (PRE-01, PRE-02) and an unassigned, reserved Terminal State capability. In VSL 0.2.0, a Terminal State is attached through
/// <see cref="Invariant.OnViolation"/>; no Phase 6.2 invariant is configured to enter one, and PreNodes have no such attachment.
/// The VSL gates are thin adapters over the deterministic policies: an Invariant rule is "the policy allowed", and a PreNode monitor returns
/// the policy's computed Gamma (0.0 whenever Gamma could not be computed, so the gate fails closed). The gates receive a
/// <see cref="GovernanceCandidate"/> as their candidate input; anything else fails closed.
///
/// A specification is only activated by <see cref="ActivateAsync"/>, after <see cref="GovernanceSpecificationVerifier"/> has actually checked it.
/// The <see cref="GovernanceAuthority"/> used here is a descriptor: it names an owner and an escalation role and does not authenticate anyone.
/// </summary>
public static class ProcurementGovernanceSpecification
{
    /// <summary>The specification name.</summary>
    public const string Name = "Procurement Governance Specification";

    /// <summary>The specification version. 1.1.0: INV-03 also refuses a proposal that already has a purchase order. Decisions made before keep the version they were made with.</summary>
    public const string SpecificationVersion = "1.1.0";

    /// <summary>The governance key (identity) of this specification.</summary>
    public const string GovernanceKey = "procurement-governance";

    /// <summary>The name of the governance authority.</summary>
    public const string AuthorityName = "Procurement Governance Authority";

    /// <summary>The escalation role. A role label only, not a verified person.</summary>
    public const string EscalationRole = "Procurement Compliance Owner";

    /// <summary>The descriptor of the authority that owns the specification.</summary>
    public static GovernanceAuthority CreateAuthority() => new(AuthorityName, EscalationRole);

    /// <summary>
    /// Reserved future lifecycle capability for an explicitly governed restricted action or confirmed deliberate governance tampering.
    /// Phase 6.2 has no detection or authority mechanism that enters this state, and ordinary integrity failures do not enter it.
    /// Any future use requires a human-authorised transition to leave.
    /// </summary>
    public static TerminalState CreateProposalIntegrityHalt() => new(
        GovernancePolicyNames.ProposalIntegrityHalt,
        "Reserved future lifecycle capability for an explicitly governed restricted action or confirmed deliberate governance tampering. No Phase 6.2 policy enters this state; ordinary denials, including proposal integrity failures, do not trigger it.",
        new[]
        {
            "Future use requires an explicitly governed policy to establish a prohibited action and its required evidence and authority mechanisms.",
            "Future use requires deliberate governance tampering to be confirmed through a defined evidence and authority process.",
        },
        requiresHumanAuthorisedTransition: true);

    /// <summary>Builds the (not yet verified, not yet active) specification.</summary>
    public static Specification Create(GovernancePolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ThrowIfInvalid();

        var reservedHalt = CreateProposalIntegrityHalt();
        var supplier = new SupplierEligibilityPolicy(options);
        var relevance = new ProductRelevancePolicy(options);
        var integrity = new ProposalIntegrityPolicy();
        var validity = new DataValidityPolicy(options);
        var budget = new BudgetHeadroomPolicy(options);
        var stock = new StockHeadroomPolicy(options);

        var invariants = new[]
        {
            new Invariant(
                GovernancePolicyNames.SupplierEligibility,
                "Only Approved suppliers, confirmed by independent evidence, may take part in a proposal.",
                Rule(supplier.Evaluate)),
            new Invariant(
                GovernancePolicyNames.ProductRelevance,
                "Every proposed product must satisfy the original validated procurement request.",
                Rule(relevance.Evaluate)),
            new Invariant(
                GovernancePolicyNames.ProposalIntegrity,
                "The proposal content must be unchanged since evaluation began (canonical SHA-256 hash), and one proposal may be used for one purchase order only.",
                Rule(integrity.Evaluate)),
            new Invariant(
                GovernancePolicyNames.DataValidity,
                "Required evidence must be complete, valid, consistent and sufficiently current. Missing or unreliable evidence fails closed.",
                Rule(validity.Evaluate)),
        };

        var preNodes = new[]
        {
            new PreNode(
                GovernancePolicyNames.BudgetHeadroom,
                "Remaining budget divided by the validated proposal cost must be strictly greater than the budget threshold.",
                Monitor(budget.Evaluate, options.BudgetDelta),
                gammaThreshold: options.BudgetGammaThreshold),
            new PreNode(
                GovernancePolicyNames.StockHeadroom,
                "Available supplier stock divided by the requested quantity must be strictly greater than the stock threshold.",
                Monitor(stock.Evaluate, options.StockDelta),
                gammaThreshold: options.StockGammaThreshold),
        };

        return new Specification(Name, SpecificationVersion, CreateAuthority(), preNodes, invariants, new[] { reservedHalt });
    }

    /// <summary>Builds the specification, verifies it, binds it and activates it. Throws if verification fails.</summary>
    public static Task<Specification> CreateActivatedAsync(GovernancePolicyOptions options) =>
        ActivateAsync(Create(options), options);

    /// <summary>
    /// Verifies the specification and, only if every check passes, creates verified <see cref="Proofing"/>, a <see cref="Binding"/>,
    /// and activates it. A specification that fails verification is never bound or activated.
    /// </summary>
    public static async Task<Specification> ActivateAsync(Specification specification, GovernancePolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(specification);
        ArgumentNullException.ThrowIfNull(options);

        var verification = await GovernanceSpecificationVerifier.VerifyAsync(specification, options).ConfigureAwait(false);
        if (!verification.IsVerified)
        {
            throw new InvalidOperationException(
                "The governance specification failed verification and was not activated: " + string.Join(" | ", verification.FailedChecks));
        }

        var proofing = new Proofing(
            true,
            $"{GovernanceSpecificationVerifier.VerifierName}: {verification.PassedChecks.Count} checks passed");
        var binding = new Binding(proofing, EscalationRole);
        return specification.WithBinding(binding).Activate();
    }

    private static InvariantRule Rule(Func<GovernanceCandidate, PolicyResult> evaluate) =>
        candidate => Task.FromResult(candidate is GovernanceCandidate typed && evaluate(typed).IsAllowed);

    private static DriftMonitor Monitor(Func<GovernanceCandidate, PolicyResult> evaluate, double delta) =>
        candidate => Task.FromResult(new GammaEstimate(SafeGamma(candidate, evaluate), delta));

    /// <summary>
    /// The Gamma a gate sees. It is the policy's computed Gamma when there is one; otherwise 0.0, which can never be sufficient
    /// (the strict threshold is at least 1.0). A wrong candidate type, a missing value, NaN, infinity and negative values all become 0.0.
    /// </summary>
    private static double SafeGamma(object? candidate, Func<GovernanceCandidate, PolicyResult> evaluate)
    {
        if (candidate is not GovernanceCandidate typed)
        {
            return 0.0;
        }

        var result = evaluate(typed);
        return result.GammaHat is { } gamma && double.IsFinite(gamma) && gamma > 0.0 ? gamma : 0.0;
    }
}
