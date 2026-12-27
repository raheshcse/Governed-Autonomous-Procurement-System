using SuperSemantics.Vsl;
using SuperSemantics.Vsl.Conformance;
using VslGovernanceDemo.Domain;
using VslGovernanceDemo.Governance;

namespace VslGovernanceDemo.Tests;

/// <summary>The hard policy (an Invariant) and the soft gate (a PreNode), each compiled with the SDK's own reference adapter.</summary>
public class InvariantTests
{
    private static CompiledGate InvariantGate(VerbaLedger ledger) =>
        new PlainReferenceAdapter().CompileInvariant(ProcurementPolicy.CreateInvariant(ledger, ProcurementPolicy.CreateTerminalState()));

    private static CompiledGate PreNodeGate(VerbaLedger ledger) =>
        new PlainReferenceAdapter().CompilePreNode(ProcurementPolicy.CreatePreNode(ledger));

    [Fact]
    public async Task The_invariant_passes_for_an_approved_supplier()
    {
        var ledger = new VerbaLedger();

        await InvariantGate(ledger)(DemoScenarios.Allowed());   // completes normally

        var record = Assert.Single(ledger.Store.AllEntries());
        Assert.Equal(true, LedgerEvidence.GateAllowed(record));
    }

    [Theory]
    [InlineData("Suspended")]
    [InlineData("Pending")]
    [InlineData("Blocked")]
    [InlineData("")]
    public async Task The_invariant_denies_every_supplier_that_is_not_approved(string status)
    {
        var ledger = new VerbaLedger();
        var request = DemoScenarios.Allowed() with { SupplierStatus = status };

        var violation = await Assert.ThrowsAsync<InvariantViolationException>(() => InvariantGate(ledger)(request));

        Assert.Equal(ProcurementPolicy.InvariantName, violation.InvariantName);
        Assert.Equal(ProcurementPolicy.TerminalStateName, violation.TerminalStateName);
        Assert.Equal(false, LedgerEvidence.GateAllowed(Assert.Single(ledger.Store.AllEntries())));
    }

    [Fact]
    public async Task An_invariant_violation_is_also_an_automation_denial()
    {
        var ledger = new VerbaLedger();
        var request = DemoScenarios.DeniedByInvariant();

        // InvariantViolationException derives from AutomationDeniedException, so a general "denied" handler catches it too.
        var denied = await Assert.ThrowsAnyAsync<AutomationDeniedException>(() => InvariantGate(ledger)(request));

        Assert.IsType<InvariantViolationException>(denied);
    }

    [Fact]
    public async Task The_prenode_passes_when_gamma_is_sufficient_and_records_the_estimate()
    {
        var ledger = new VerbaLedger();

        await PreNodeGate(ledger)(DemoScenarios.Allowed());

        var record = Assert.Single(ledger.Store.AllEntries());
        Assert.Equal(true, LedgerEvidence.GateAllowed(record));
        Assert.Equal(1.25, LedgerEvidence.Number(record, "gamma_hat")!.Value, precision: 6);
        Assert.Equal(ProcurementPolicy.GammaThreshold, LedgerEvidence.Number(record, "gamma_threshold"));
    }

    [Fact]
    public async Task The_prenode_denies_when_gamma_is_insufficient()
    {
        var ledger = new VerbaLedger();

        var denied = await Assert.ThrowsAsync<AutomationDeniedException>(() => PreNodeGate(ledger)(DemoScenarios.DeniedByPreNode()));

        Assert.Contains(ProcurementPolicy.PreNodeName, denied.Reason);
        Assert.Equal(false, LedgerEvidence.GateAllowed(Assert.Single(ledger.Store.AllEntries())));
    }

    [Fact]
    public async Task The_prenode_does_not_care_about_the_supplier_and_the_invariant_does_not_care_about_gamma()
    {
        var ledger = new VerbaLedger();
        var suspendedButRoomy = DemoScenarios.DeniedByInvariant();   // Gamma 1.25, supplier Suspended

        await PreNodeGate(ledger)(suspendedButRoomy);                // the margin alone is fine
        await Assert.ThrowsAsync<InvariantViolationException>(() => InvariantGate(ledger)(suspendedButRoomy));   // the hard rule is not
    }

    [Fact]
    public async Task The_reference_adapter_passes_the_sdks_own_conformance_suite()
    {
        Assert.Empty(await ConformanceSuite.RunAsync(new PlainReferenceAdapter()));
    }
}
