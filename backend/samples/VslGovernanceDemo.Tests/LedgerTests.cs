using SuperSemantics.Vsl;
using VslGovernanceDemo.Domain;
using VslGovernanceDemo.Governance;

namespace VslGovernanceDemo.Tests;

/// <summary>What gets written to the VERBA Ledger, how it is read back, and what the hash check does and does not show.</summary>
public class LedgerTests
{
    // ---------------------------------------------------------------- gate-decision and action records

    [Fact]
    public async Task An_allowed_decision_writes_two_gate_records_then_one_action_record_under_one_decision_id()
    {
        using var rig = new DemoRig();

        var outcome = await rig.Runner.RunAsync(DemoScenarios.Allowed());

        Assert.Equal(3, outcome.Evidence.Count);
        Assert.All(outcome.Evidence, e => Assert.Equal("decision-allowed-001", e.DecisionId));
        Assert.All(outcome.Evidence, e => Assert.Equal(ProcurementPolicy.IdentityKey, e.IdentityKey));

        Assert.True(LedgerEvidence.IsGateDecision(outcome.Evidence[0]));
        Assert.Equal(ProcurementPolicy.InvariantName, LedgerEvidence.GateName(outcome.Evidence[0]));
        Assert.True(LedgerEvidence.IsGateDecision(outcome.Evidence[1]));
        Assert.Equal(ProcurementPolicy.PreNodeName, LedgerEvidence.GateName(outcome.Evidence[1]));
        Assert.True(LedgerEvidence.IsAction(outcome.Evidence[2]));
        Assert.Equal(ProcurementPolicy.ActionName, LedgerEvidence.ActionName(outcome.Evidence[2]));
    }

    [Fact]
    public async Task A_gate_record_carries_the_estimate_the_threshold_and_the_verdict()
    {
        using var rig = new DemoRig();

        var outcome = await rig.Runner.RunAsync(DemoScenarios.Allowed());

        var gate = outcome.Evidence.Single(e => LedgerEvidence.GateName(e) == ProcurementPolicy.PreNodeName);
        Assert.Equal(true, LedgerEvidence.GateAllowed(gate));
        Assert.Equal(1.25, LedgerEvidence.Number(gate, "gamma_hat")!.Value, precision: 6);
        Assert.Equal(0.05, LedgerEvidence.Number(gate, "delta_estimation_error")!.Value, precision: 6);
        Assert.Equal(1.1, LedgerEvidence.Number(gate, "gamma_threshold")!.Value, precision: 6);
        Assert.Equal(1.1, LedgerEvidence.Number(gate, "required_gamma_hat")!.Value, precision: 6);
        Assert.Equal(false, gate.Payload[LedgerWire.DriftDetectedKey]);
    }

    [Fact]
    public async Task A_denied_gate_record_says_allowed_false_and_flags_drift_and_no_action_record_follows()
    {
        using var rig = new DemoRig();

        var outcome = await rig.Runner.RunAsync(DemoScenarios.DeniedByPreNode());

        Assert.Equal(2, outcome.Evidence.Count);   // Invariant allowed, PreNode denied
        var denial = outcome.Evidence[^1];
        Assert.Equal(ProcurementPolicy.PreNodeName, LedgerEvidence.GateName(denial));
        Assert.Equal(false, LedgerEvidence.GateAllowed(denial));
        Assert.Equal(true, denial.Payload[LedgerWire.DriftDetectedKey]);
        Assert.Equal(1.0204, LedgerEvidence.Number(denial, "gamma_hat")!.Value, precision: 3);
        Assert.DoesNotContain(outcome.Evidence, LedgerEvidence.IsAction);
    }

    [Fact]
    public async Task Each_decision_keeps_its_own_decision_id()
    {
        using var rig = new DemoRig();

        await rig.Runner.RunAsync(DemoScenarios.Allowed());
        await rig.Runner.RunAsync(DemoScenarios.DeniedByPreNode());
        await rig.Runner.RunAsync(DemoScenarios.DeniedByInvariant());

        var byDecision = rig.Ledger.Store.AllEntries().GroupBy(e => e.DecisionId).ToDictionary(g => g.Key!, g => g.Count());
        Assert.Equal(3, byDecision["decision-allowed-001"]);
        Assert.Equal(2, byDecision["decision-denied-gamma-002"]);
        Assert.Equal(1, byDecision["decision-denied-invariant-003"]);
    }

    // ---------------------------------------------------------------- enforcement

    [Fact]
    public async Task Enforcement_for_an_allowed_scenario_is_before_action()
    {
        using var rig = new DemoRig();

        var outcome = await rig.Runner.RunAsync(DemoScenarios.Allowed());

        Assert.Equal(Enforcement.BeforeAction, outcome.Enforcement);
        Assert.Equal(Enforcement.BeforeAction, rig.Ledger.Enforcement("decision-allowed-001"));
    }

    [Fact]
    public async Task Enforcement_for_a_denied_scenario_is_before_action_because_the_gate_denied_and_no_action_followed()
    {
        using var rig = new DemoRig();

        var byGamma = await rig.Runner.RunAsync(DemoScenarios.DeniedByPreNode());
        var byInvariant = await rig.Runner.RunAsync(DemoScenarios.DeniedByInvariant());

        Assert.Equal(Enforcement.BeforeAction, byGamma.Enforcement);
        Assert.Equal(Enforcement.BeforeAction, byInvariant.Enforcement);
        Assert.False(byGamma.ActionExecuted);
        Assert.False(byInvariant.ActionExecuted);
    }

    [Fact]
    public async Task EnforcementByDecision_reports_every_decision()
    {
        using var rig = new DemoRig();
        await rig.Runner.RunAsync(DemoScenarios.Allowed());
        await rig.Runner.RunAsync(DemoScenarios.DeniedByPreNode());
        await rig.Runner.RunAsync(DemoScenarios.DeniedByInvariant());

        var all = rig.Ledger.EnforcementByDecision();

        Assert.Equal(3, all.Count);
        Assert.All(all.Values, e => Assert.Equal(Enforcement.BeforeAction, e));
    }

    [Fact]
    public void The_ledger_does_not_write_itself_an_allow_with_no_action_record_cannot_be_judged()
    {
        var ledger = new VerbaLedger();
        ledger.WriteGateDecision(ProcurementPolicy.IdentityKey, ProcurementPolicy.PreNodeName, allowed: true, decisionId: "d-1");
        // The action may have run, but nobody recorded it. The ledger cannot tell.

        Assert.Equal(Enforcement.NotObserved, ledger.Enforcement("d-1"));
    }

    [Fact]
    public void An_action_with_no_gate_record_is_reported_as_after_action()
    {
        var ledger = new VerbaLedger();
        ledger.WriteAction(ProcurementPolicy.IdentityKey, ProcurementPolicy.ActionName, "d-2");

        Assert.Equal(Enforcement.AfterAction, ledger.Enforcement("d-2"));
    }

    [Fact]
    public void An_action_recorded_after_a_denial_is_reported_as_after_action()
    {
        var ledger = new VerbaLedger();
        ledger.WriteGateDecision(ProcurementPolicy.IdentityKey, ProcurementPolicy.PreNodeName, allowed: false, decisionId: "d-3");
        ledger.WriteAction(ProcurementPolicy.IdentityKey, ProcurementPolicy.ActionName, "d-3");   // somebody ran the action anyway

        Assert.Equal(Enforcement.AfterAction, ledger.Enforcement("d-3"));
    }

    // ---------------------------------------------------------------- durable JSONL storage and integrity

    [Fact]
    public async Task The_jsonl_ledger_is_durable_and_verifies_when_reopened_from_disk()
    {
        using var rig = new DemoRig();
        await rig.Runner.RunAsync(DemoScenarios.Allowed());
        await rig.Runner.RunAsync(DemoScenarios.DeniedByPreNode());
        await rig.Runner.RunAsync(DemoScenarios.DeniedByInvariant());

        Assert.True(rig.Ledger.VerifyIntegrity());
        Assert.Equal(6, File.ReadAllLines(rig.LedgerPath).Count(l => l.Length > 0));   // 3 + 2 + 1 records

        var reopened = new VerbaLedger(new JsonlLedgerStore(rig.LedgerPath));   // a "later process"
        Assert.True(reopened.VerifyIntegrity());
        Assert.Equal(6, reopened.Store.AllEntries().Count());
        Assert.Equal(3, reopened.EnforcementByDecision().Count);
    }

    [Fact]
    public async Task Entries_are_hash_chained_in_sequence()
    {
        using var rig = new DemoRig();
        await rig.Runner.RunAsync(DemoScenarios.Allowed());

        var entries = rig.Ledger.Store.AllEntries().OrderBy(e => e.Sequence).ToList();

        Assert.Equal(new[] { 0, 1, 2 }, entries.Select(e => e.Sequence));
        Assert.Equal(LedgerWire.GenesisHash, entries[0].PrevHash);
        Assert.Equal(entries[0].EntryHash, entries[1].PrevHash);
        Assert.Equal(entries[1].EntryHash, entries[2].PrevHash);
    }

    [Fact]
    public async Task Editing_a_recorded_value_in_a_copy_makes_integrity_verification_fail_and_leaves_the_original_valid()
    {
        using var rig = new DemoRig();
        await rig.Runner.RunAsync(DemoScenarios.Allowed());
        var copyPath = Path.Combine(rig.Folder, "edited-copy.jsonl");

        LedgerTamper.CopyWithEdit(rig.LedgerPath, copyPath, "decision-allowed-001", "decision-EDITED");

        Assert.False(new VerbaLedger(new JsonlLedgerStore(copyPath)).VerifyIntegrity());
        Assert.True(new VerbaLedger(new JsonlLedgerStore(rig.LedgerPath)).VerifyIntegrity());
    }

    [Fact]
    public async Task A_valid_hash_chain_does_not_prove_the_approval_was_correct()
    {
        // The approval below is a perfectly recorded, perfectly chained entry for a decision nobody should have approved
        // (the supplier is suspended). The ledger faithfully records the facts it is given; it does not judge them.
        using var rig = new DemoRig();
        rig.Ledger.WriteGateDecision(ProcurementPolicy.IdentityKey, ProcurementPolicy.InvariantName, allowed: true, decisionId: "d-wrong");   // a wrong "allow"
        rig.Ledger.WriteAction(ProcurementPolicy.IdentityKey, ProcurementPolicy.ActionName, "d-wrong");

        Assert.True(rig.Ledger.VerifyIntegrity());
        Assert.Equal(Enforcement.BeforeAction, rig.Ledger.Enforcement("d-wrong"));
    }

    [Fact]
    public void An_empty_ledger_is_trivially_intact()
    {
        Assert.True(new VerbaLedger().VerifyIntegrity());
    }
}
