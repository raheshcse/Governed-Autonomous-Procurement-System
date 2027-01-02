using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using SuperSemantics.Vsl;
using SuperSemantics.Vsl.Conformance;

namespace Procurement.Governance.Specifications;

/// <summary>
/// Phase 6.5: evaluates a procurement proposal through the ACTIVATED VSL specification.
///
/// What VSL does here: the specification's Invariants and PreNodes are compiled into VSL gates by the SDK's <see cref="IVslAdapter"/>
/// (the SDK's own <see cref="PlainReferenceAdapter"/> by default) and every gate is executed. A gate that denies throws the SDK's
/// <see cref="InvariantViolationException"/> or <see cref="AutomationDeniedException"/>; that is the pass/fail signal.
///
/// Any <see cref="IVslAdapter"/> can compile the gates; the API passes the Microsoft Agent Framework adapter (<c>MafAdapter</c>), so this project
/// stays free of the Agent Framework.
///
/// Policy evaluation happens twice per condition (once inside the gate, once for the findings). This is deliberate and safe: the policies are pure
/// (no I/O, no state), the evidence is collected once before evaluation, so nothing is fetched twice and the two runs cannot differ. Capturing the
/// result inside the gate instead would need shared mutable state on a specification that is a singleton used concurrently. The agreement check below
/// turns any difference into a fail-closed result.
///
/// What this class adds (application side, not an SDK feature): it runs ALL six gates instead of stopping at the first denial, so a denial
/// can explain every failed condition; it asks the same deterministic policies for their structured findings and Gamma values; it checks
/// that the gate and the policy agree (if they ever disagree the condition fails closed); and it turns the result into a
/// <see cref="GovernanceDecision"/>. The policies remain the single source of truth for every rule; Gamma is calculated only by the policies.
///
/// It does not approve, execute or record anything. It writes no ledger (Phase 6.6) and changes no data. Ordinary denials are results,
/// never exceptions, and never a Terminal State: a Terminal State is reported only if VSL itself reports one.
/// </summary>
public sealed class ProcurementGovernanceService
{
    /// <summary>Evaluation order: integrity first, then who and what, then data validity, then the two preconditions.</summary>
    private static readonly (string Id, string Code, GovernanceConditionKind Kind)[] Order =
    {
        (GovernancePolicyNames.ProposalIntegrity, "INV-03", GovernanceConditionKind.Invariant),
        (GovernancePolicyNames.SupplierEligibility, "INV-01", GovernanceConditionKind.Invariant),
        (GovernancePolicyNames.ProductRelevance, "INV-02", GovernanceConditionKind.Invariant),
        (GovernancePolicyNames.DataValidity, "INV-04", GovernanceConditionKind.Invariant),
        (GovernancePolicyNames.BudgetHeadroom, "PRE-01", GovernanceConditionKind.Precondition),
        (GovernancePolicyNames.StockHeadroom, "PRE-02", GovernanceConditionKind.Precondition),
    };

    private readonly Specification _specification;
    private readonly GovernanceEvidenceCollector _collector;
    private readonly Dictionary<string, CompiledGate> _gates = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Func<GovernanceCandidate, PolicyResult>> _policies;

    /// <summary>
    /// Creates the service. The specification must already be ACTIVE (verified, bound and activated by
    /// <see cref="ProcurementGovernanceSpecification.ActivateAsync"/>); a draft is refused. Each required gate must exist exactly once.
    /// </summary>
    public ProcurementGovernanceService(
        Specification specification,
        GovernancePolicyOptions options,
        GovernanceEvidenceCollector collector,
        IVslAdapter? adapter = null)
    {
        ArgumentNullException.ThrowIfNull(specification);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(collector);

        if (specification.ActivatedAt is null)
        {
            throw new InvalidOperationException("The procurement governance specification is not active. Verify, bind and activate it first.");
        }

        options.ThrowIfInvalid();
        _specification = specification;
        _collector = collector;
        adapter ??= new PlainReferenceAdapter();

        foreach (var (id, _, kind) in Order)
        {
            if (kind == GovernanceConditionKind.Invariant)
            {
                var invariants = specification.Invariants.Where(i => i.Name == id).ToArray();
                _gates[id] = invariants.Length == 1
                    ? adapter.CompileInvariant(invariants[0])
                    : throw new InvalidOperationException($"The specification must contain invariant '{id}' exactly once.");
            }
            else
            {
                var nodes = specification.PreNodes.Where(n => n.Name == id).ToArray();
                _gates[id] = nodes.Length == 1
                    ? adapter.CompilePreNode(nodes[0])
                    : throw new InvalidOperationException($"The specification must contain PreNode '{id}' exactly once.");
            }
        }

        var supplier = new SupplierEligibilityPolicy(options);
        var relevance = new ProductRelevancePolicy(options);
        var integrity = new ProposalIntegrityPolicy();
        var validity = new DataValidityPolicy(options);
        var budget = new BudgetHeadroomPolicy(options);
        var stock = new StockHeadroomPolicy(options);
        _policies = new Dictionary<string, Func<GovernanceCandidate, PolicyResult>>(StringComparer.Ordinal)
        {
            [GovernancePolicyNames.ProposalIntegrity] = integrity.Evaluate,
            [GovernancePolicyNames.SupplierEligibility] = supplier.Evaluate,
            [GovernancePolicyNames.ProductRelevance] = relevance.Evaluate,
            [GovernancePolicyNames.DataValidity] = validity.Evaluate,
            [GovernancePolicyNames.BudgetHeadroom] = budget.Evaluate,
            [GovernancePolicyNames.StockHeadroom] = stock.Evaluate,
        };
    }

    /// <summary>The specification identifiers evaluated by this service, in evaluation order.</summary>
    public static IReadOnlyList<string> ConditionIds { get; } = Order.Select(o => o.Id).ToArray();

    /// <summary>The active VSL specification this service executes.</summary>
    public Specification Specification => _specification;

    /// <summary>Seals the proposal, collects independent evidence, then evaluates the specification. Cancellation propagates.</summary>
    public async Task<GovernanceDecision> EvaluateAsync(GovernanceProposal proposal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);
        var candidate = await _collector.PrepareAsync(proposal, cancellationToken).ConfigureAwait(false);
        return await EvaluateAsync(candidate, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>Evaluates an already prepared candidate through the six VSL gates. Never throws for a denial.</summary>
    public async Task<GovernanceDecision> EvaluateAsync(GovernanceCandidate candidate, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        var results = new List<GovernanceConditionResult>(Order.Length);
        foreach (var (id, code, kind) in Order)
        {
            cancellationToken.ThrowIfCancellationRequested();
            results.Add(await EvaluateConditionAsync(id, code, kind, candidate).ConfigureAwait(false));
        }

        var terminal = results.Any(r => r.TerminalStateName is not null);
        var kindOfDecision = terminal
            ? GovernanceDecisionKind.TerminalState
            : results.All(r => r.Passed) ? GovernanceDecisionKind.Allowed : GovernanceDecisionKind.Denied;

        return new GovernanceDecision(
            candidate.Proposal.RunId,
            candidate.Proposal.ProductId,
            candidate.Proposal.SupplierId,
            _specification.Name,
            _specification.Version,
            kindOfDecision,
            results,
            Availability(candidate.Evidence),
            candidate.EvaluatedAt,
            candidate.Sealed.Hash);
    }

    private async Task<GovernanceConditionResult> EvaluateConditionAsync(string id, string code, GovernanceConditionKind kind, GovernanceCandidate candidate)
    {
        // 1. The VSL gate decides.
        var gatePassed = false;
        string? vslReason = null;
        string? terminalState = null;
        string? gateError = null;
        string? denialIdentity = null;
        try
        {
            await _gates[id](candidate).ConfigureAwait(false);
            gatePassed = true;
        }
        catch (InvariantViolationException violation)
        {
            // Subclass of AutomationDeniedException, so it is caught first.
            vslReason = violation.Reason;
            terminalState = violation.TerminalStateName;
            denialIdentity = violation.IdentityKey;
        }
        catch (AutomationDeniedException denied)
        {
            vslReason = denied.Reason;
            denialIdentity = denied.IdentityKey;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // An unexpected failure is never an approval. Only the exception TYPE is kept: its text could contain internal detail.
            gateError = ex.GetType().Name;
        }

        // 2. The same deterministic policy explains the decision (findings, evidence, Gamma).
        PolicyResult? policy = null;
        string? policyError = null;
        try
        {
            policy = _policies[id](candidate);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            policyError = ex.GetType().Name;
        }

        if (gateError is not null || policyError is not null)
        {
            var finding = new PolicyFinding("governance.condition_error", $"The condition could not be evaluated safely ({gateError ?? policyError}). It fails closed.");
            return new GovernanceConditionResult(id, code, kind, false, PolicyOutcome.InsufficientEvidence, vslReason, new[] { finding },
                policy?.Evidence ?? EmptyEvidence, policy?.GammaHat, policy?.RequiredGammaHat, terminalState, denialIdentity);
        }

        // 3. Gate and policy must agree. If they ever do not, the condition fails closed.
        if (gatePassed != policy!.IsAllowed)
        {
            var finding = new PolicyFinding("governance.gate_policy_inconsistent", "The VSL gate and the governance policy disagree, so the condition fails closed.");
            return new GovernanceConditionResult(id, code, kind, false, PolicyOutcome.InsufficientEvidence, vslReason,
                policy.Findings.Append(finding).ToArray(), policy.Evidence, policy.GammaHat, policy.RequiredGammaHat, terminalState, denialIdentity);
        }

        return new GovernanceConditionResult(id, code, kind, gatePassed, policy.Outcome, vslReason, policy.Findings, policy.Evidence,
            policy.GammaHat, policy.RequiredGammaHat, terminalState, denialIdentity);
    }

    private static readonly IReadOnlyDictionary<string, string> EmptyEvidence = new Dictionary<string, string>();

    private static IReadOnlyList<GovernanceEvidenceAvailability> Availability(GovernanceEvidenceBundle bundle) => new[]
    {
        Item("supplier", bundle.Supplier.IsAvailable, bundle.Supplier.UnavailableReason),
        Item("product_relevance", bundle.Relevance.IsAvailable, bundle.Relevance.UnavailableReason),
        Item("budget_allocation", bundle.BudgetAllocation.IsAvailable, bundle.BudgetAllocation.UnavailableReason),
        Item("budget_commitments", bundle.BudgetCommitments.IsAvailable, bundle.BudgetCommitments.UnavailableReason),
        Item("stock_on_hand", bundle.StockOnHand.IsAvailable, bundle.StockOnHand.UnavailableReason),
        Item("stock_reservations", bundle.StockReservations.IsAvailable, bundle.StockReservations.UnavailableReason),
        Item("proposal_use", bundle.ProposalUse.IsAvailable, bundle.ProposalUse.UnavailableReason),
    };

    private static GovernanceEvidenceAvailability Item(string name, bool available, string? reason) => new(name, available, available ? null : reason);
}
