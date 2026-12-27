using SuperSemantics.Vsl;
using SuperSemantics.Vsl.Conformance;
using VslGovernanceDemo.Actions;
using VslGovernanceDemo.Domain;

namespace VslGovernanceDemo.Governance;

/// <summary>
/// Runs one decision: gates first, then (only if every gate allowed) the protected action, then the action record.
/// This class is the application's side of the contract. VSL gives gates and a ledger; this code decides the order and does the writing.
/// </summary>
public sealed class GovernedProcurementRunner
{
    private readonly VerbaLedger _ledger;
    private readonly ProposalApprovalAction _action;
    private readonly List<(string Name, CompiledGate Gate)> _gates = new();

    public GovernedProcurementRunner(VerbaLedger ledger, Specification specification, ProposalApprovalAction action, IVslAdapter? adapter = null)
    {
        ArgumentNullException.ThrowIfNull(ledger);
        ArgumentNullException.ThrowIfNull(specification);
        ArgumentNullException.ThrowIfNull(action);

        if (specification.ActivatedAt is null)
        {
            throw new InvalidOperationException("The specification is not active. Proof it, bind it and call Activate() first.");
        }

        _ledger = ledger;
        _action = action;

        // PlainReferenceAdapter is the SDK's own minimal adapter: a direct call, no framework. It writes nothing to the ledger.
        adapter ??= new PlainReferenceAdapter();

        // Hard rules first: there is no point scoring a margin for a proposal that is not allowed at all.
        foreach (var invariant in specification.Invariants)
        {
            _gates.Add((invariant.Name, adapter.CompileInvariant(invariant)));
        }

        foreach (var preNode in specification.PreNodes)
        {
            _gates.Add((preNode.Name, adapter.CompilePreNode(preNode)));
        }
    }

    public async Task<GovernanceOutcome> RunAsync(ProcurementRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);

        string? deniedBy = null;
        string? reason = null;
        string? terminalState = null;

        foreach (var (name, gate) in _gates)
        {
            try
            {
                await gate(request);
            }
            catch (InvariantViolationException violation)   // subclass of AutomationDeniedException, so it must be caught first
            {
                deniedBy = violation.InvariantName;
                reason = violation.Reason;
                terminalState = violation.TerminalStateName;
                break;
            }
            catch (AutomationDeniedException denied)
            {
                deniedBy = name;
                reason = denied.Reason;
                break;
            }
            // Any other exception (for example LedgerIntegrityException from a broken ledger) is NOT caught: it stops the run,
            // so the protected action below is never reached. Failing closed is intended.
        }

        var actionExecuted = false;
        if (deniedBy is null)
        {
            // Only reachable when every gate returned normally.
            _action.Execute(request);
            actionExecuted = true;

            // The ledger does not write itself: record the action explicitly, under the same decisionId as the gate records.
            _ledger.WriteAction(ProcurementPolicy.IdentityKey, ProcurementPolicy.ActionName, request.DecisionId);
        }

        return new GovernanceOutcome(
            request.DecisionId,
            Allowed: deniedBy is null,
            ActionExecuted: actionExecuted,
            DeniedBy: deniedBy,
            Reason: reason,
            TerminalStateName: terminalState,
            Enforcement: _ledger.Enforcement(request.DecisionId),
            LedgerIntact: _ledger.VerifyIntegrity(),
            Evidence: LedgerEvidence.ForDecision(_ledger, request.DecisionId));
    }
}
