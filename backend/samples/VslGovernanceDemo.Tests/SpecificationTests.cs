using SuperSemantics.Vsl;
using VslGovernanceDemo.Governance;

namespace VslGovernanceDemo.Tests;

/// <summary>Specification, Binding and Proofing: the order the SDK enforces before a policy bundle can be active.</summary>
public class SpecificationTests
{
    [Fact]
    public void The_demo_specification_is_active_and_bundles_the_constructs()
    {
        var spec = ProcurementPolicy.CreateActivatedSpecification(new VerbaLedger(), ProcurementPolicy.CreateAuthority());

        Assert.NotNull(spec.ActivatedAt);
        Assert.NotNull(spec.Binding);
        Assert.True(spec.Binding!.Proofing.Verified);
        Assert.Equal(ProcurementPolicy.PreNodeName, Assert.Single(spec.PreNodes).Name);
        Assert.Equal(ProcurementPolicy.InvariantName, Assert.Single(spec.Invariants).Name);
        Assert.Equal(ProcurementPolicy.TerminalStateName, Assert.Single(spec.TerminalStates).Name);
        Assert.Same(spec.TerminalStates[0], spec.Invariants[0].OnViolation);
    }

    [Fact]
    public void A_specification_cannot_be_activated_without_a_binding()
    {
        var draft = new Specification("draft", "0.1.0", ProcurementPolicy.CreateAuthority());

        Assert.Null(draft.ActivatedAt);
        Assert.Throws<InvalidOperationException>(() => { _ = draft.Activate(); });
    }

    [Fact]
    public void A_binding_cannot_be_created_from_unverified_proofing()
    {
        var unverified = new Proofing(Verified: false, VerifiedAgainst: "nothing");

        Assert.Throws<ArgumentException>(() => { _ = new Binding(unverified, "procurement-governance-board"); });
    }

    [Fact]
    public void An_active_specification_cannot_be_activated_twice()
    {
        var spec = ProcurementPolicy.CreateActivatedSpecification(new VerbaLedger(), ProcurementPolicy.CreateAuthority());

        Assert.Throws<InvalidOperationException>(() => { _ = spec.Activate(); });
    }

    [Fact]
    public void The_invariant_is_marked_as_unbypassable_and_the_terminal_state_needs_a_human_to_leave()
    {
        var terminal = ProcurementPolicy.CreateTerminalState();
        var invariant = ProcurementPolicy.CreateInvariant(new VerbaLedger(), terminal);

        Assert.True(invariant.CannotBeBypassed);
        Assert.True(terminal.RequiresHumanAuthorisedTransition);
    }
}
