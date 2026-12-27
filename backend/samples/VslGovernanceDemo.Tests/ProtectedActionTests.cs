using SuperSemantics.Vsl;
using VslGovernanceDemo.Domain;
using VslGovernanceDemo.Governance;

namespace VslGovernanceDemo.Tests;

/// <summary>A denied decision must never reach the protected action.</summary>
public class ProtectedActionTests
{
    [Fact]
    public async Task An_allowed_decision_runs_the_protected_action_exactly_once()
    {
        using var rig = new DemoRig();

        var outcome = await rig.Runner.RunAsync(DemoScenarios.Allowed());

        Assert.True(outcome.Allowed);
        Assert.True(outcome.ActionExecuted);
        Assert.Null(outcome.DeniedBy);
        Assert.Equal(new[] { "decision-allowed-001" }, rig.Action.ExecutedDecisionIds);
    }

    [Fact]
    public async Task A_decision_denied_by_the_prenode_does_not_run_the_action()
    {
        using var rig = new DemoRig();

        var outcome = await rig.Runner.RunAsync(DemoScenarios.DeniedByPreNode());

        Assert.False(outcome.Allowed);
        Assert.False(outcome.ActionExecuted);
        Assert.Equal(ProcurementPolicy.PreNodeName, outcome.DeniedBy);
        Assert.Equal(0, rig.Action.ExecutionCount);
        Assert.DoesNotContain(outcome.Evidence, LedgerEvidence.IsAction);   // and no action record was written either
    }

    [Fact]
    public async Task A_decision_denied_by_the_invariant_does_not_run_the_action_and_stops_before_the_prenode()
    {
        using var rig = new DemoRig();

        var outcome = await rig.Runner.RunAsync(DemoScenarios.DeniedByInvariant());

        Assert.False(outcome.Allowed);
        Assert.False(outcome.ActionExecuted);
        Assert.Equal(ProcurementPolicy.InvariantName, outcome.DeniedBy);
        Assert.Equal(ProcurementPolicy.TerminalStateName, outcome.TerminalStateName);
        Assert.Equal(0, rig.Action.ExecutionCount);

        var record = Assert.Single(outcome.Evidence);   // only the Invariant was evaluated: the PreNode never ran
        Assert.Equal(ProcurementPolicy.InvariantName, LedgerEvidence.GateName(record));
    }

    [Fact]
    public async Task A_denial_does_not_block_a_later_valid_decision()
    {
        using var rig = new DemoRig();

        await rig.Runner.RunAsync(DemoScenarios.DeniedByInvariant());
        var outcome = await rig.Runner.RunAsync(DemoScenarios.Allowed());

        Assert.True(outcome.Allowed);
        Assert.Equal(new[] { "decision-allowed-001" }, rig.Action.ExecutedDecisionIds);
    }

    [Fact]
    public async Task A_broken_ledger_stops_the_run_before_the_action()
    {
        using var rig = new DemoRig();
        await rig.Runner.RunAsync(DemoScenarios.Allowed());
        var tamperedPath = Path.Combine(rig.Folder, "tampered.jsonl");
        LedgerTamper.CopyWithEdit(rig.LedgerPath, tamperedPath, "decision-allowed-001", "decision-EDITED", lastOccurrence: true);   // edits the last entry

        var brokenLedger = new VerbaLedger(new JsonlLedgerStore(tamperedPath));
        var action = new VslGovernanceDemo.Actions.ProposalApprovalAction();
        var runner = new GovernedProcurementRunner(brokenLedger, ProcurementPolicy.CreateActivatedSpecification(brokenLedger, ProcurementPolicy.CreateAuthority()), action);

        // The gate cannot record its decision on a broken chain, so it fails closed: no decision, no action.
        await Assert.ThrowsAsync<LedgerIntegrityException>(() => runner.RunAsync(DemoScenarios.Allowed() with { DecisionId = "decision-after-tamper" }));
        Assert.Equal(0, action.ExecutionCount);
    }

    [Fact]
    public void A_specification_that_is_not_active_cannot_be_run()
    {
        var ledger = new VerbaLedger();
        var draft = new Specification("draft-only", "0.1.0", ProcurementPolicy.CreateAuthority());

        Assert.Throws<InvalidOperationException>(() =>
        {
            _ = new GovernedProcurementRunner(ledger, draft, new VslGovernanceDemo.Actions.ProposalApprovalAction());
        });
    }
}
