using Procurement.Governance.Policies;
using Procurement.Governance.Specifications;
using SuperSemantics.Vsl;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Specifications;

public class ProcurementGovernanceSpecificationTests
{
    private static Specification Spec() => ProcurementGovernanceSpecification.Create(Options());

    [Fact]
    public void Has_the_required_identity()
    {
        var spec = Spec();
        Assert.Equal("Procurement Governance Specification", spec.Name);
        Assert.Equal("1.1.0", spec.Version); // 1.1.0: INV-03 also covers the use of a proposal for one order only
        Assert.Equal("procurement-governance", ProcurementGovernanceSpecification.GovernanceKey);
    }

    [Fact]
    public void Authority_and_escalation_role_are_set()
    {
        var spec = Spec();
        Assert.Equal("Procurement Governance Authority", spec.ApprovedBy.Name);
        Assert.Equal("Procurement Compliance Owner", spec.ApprovedBy.EscalationContact);
    }

    [Fact]
    public void Contains_exactly_the_four_invariants()
    {
        var names = Spec().Invariants.Select(i => i.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(
            new[] { "inv-01-supplier-eligibility", "inv-02-product-relevance", "inv-03-proposal-integrity", "inv-04-data-validity" },
            names);
        Assert.All(Spec().Invariants, i => Assert.True(i.CannotBeBypassed));
    }

    [Fact]
    public void Contains_exactly_the_two_pre_nodes_with_the_configured_thresholds()
    {
        var spec = Spec();
        Assert.Equal(2, spec.PreNodes.Count);
        Assert.All(spec.PreNodes, n => Assert.Equal(1.10, n.GammaThreshold));

        var custom = ProcurementGovernanceSpecification.Create(new GovernancePolicyOptions { BudgetGammaThreshold = 1.5, StockGammaThreshold = 1.25 });
        Assert.Equal(1.5, custom.PreNodes.Single(n => n.Name == "pre-01-budget-headroom").GammaThreshold);
        Assert.Equal(1.25, custom.PreNodes.Single(n => n.Name == "pre-02-stock-headroom").GammaThreshold);
    }

    [Fact]
    public void Defines_a_reserved_terminal_state_requiring_a_human()
    {
        var spec = Spec();
        var terminal = Assert.Single(spec.TerminalStates);
        Assert.Equal("proposal-integrity-halt", terminal.Name);
        Assert.True(terminal.RequiresHumanAuthorisedTransition);
        Assert.Contains("Reserved future lifecycle capability", terminal.Description);
        Assert.All(spec.Invariants, invariant => Assert.Null(invariant.OnViolation));
    }

    [Fact]
    public async Task Verifier_rejects_a_terminal_state_attached_to_any_ordinary_invariant()
    {
        var good = Spec();
        var terminal = Assert.Single(good.TerminalStates);

        foreach (var target in good.Invariants)
        {
            var attachedInvariants = good.Invariants.Select(invariant =>
                invariant.Name == target.Name
                    ? new Invariant(invariant.Name, invariant.Description, invariant.Rule, onViolation: terminal)
                    : invariant);
            var invalid = new Specification(
                good.Name, good.Version, good.ApprovedBy, good.PreNodes, attachedInvariants, good.TerminalStates);

            var report = await GovernanceSpecificationVerifier.VerifyAsync(invalid, Options());

            Assert.False(report.IsVerified);
            Assert.Contains(report.FailedChecks, check => check.Contains("No Phase 6.2 invariant", StringComparison.Ordinal));
        }
    }

    [Fact]
    public void A_created_specification_is_neither_bound_nor_active()
    {
        var spec = Spec();
        Assert.Null(spec.Binding);
        Assert.Null(spec.ActivatedAt);
    }

    [Fact]
    public async Task Verifier_passes_the_real_specification_and_records_what_it_checked()
    {
        var report = await GovernanceSpecificationVerifier.VerifyAsync(Spec(), Options());
        Assert.True(report.IsVerified, string.Join(" | ", report.FailedChecks));
        Assert.Empty(report.FailedChecks);
        Assert.True(report.PassedChecks.Count >= 10);
    }

    [Fact]
    public async Task Verifier_rejects_a_specification_that_is_wrong()
    {
        var good = Spec();
        var wrongName = new Specification("Something Else", "1.0.0", good.ApprovedBy, good.PreNodes, good.Invariants, good.TerminalStates);
        var missingTerminal = new Specification(good.Name, good.Version, good.ApprovedBy, good.PreNodes, good.Invariants, Array.Empty<TerminalState>());
        var missingInvariant = new Specification(good.Name, good.Version, good.ApprovedBy, good.PreNodes, good.Invariants.Skip(1), good.TerminalStates);
        var weakTerminal = new Specification(
            good.Name, good.Version, good.ApprovedBy, good.PreNodes, good.Invariants,
            new[] { new TerminalState("proposal-integrity-halt", "x", null, requiresHumanAuthorisedTransition: false) });
        var terminalAttachedToInvariant = new Specification(
            good.Name,
            good.Version,
            good.ApprovedBy,
            good.PreNodes,
            good.Invariants.Select(i => new Invariant(i.Name, i.Description, i.Rule, onViolation: good.TerminalStates.Single())),
            good.TerminalStates);

        foreach (var bad in new[] { wrongName, missingTerminal, missingInvariant, weakTerminal, terminalAttachedToInvariant })
        {
            var report = await GovernanceSpecificationVerifier.VerifyAsync(bad, Options());
            Assert.False(report.IsVerified);
            Assert.NotEmpty(report.FailedChecks);
        }
    }

    [Fact]
    public async Task Activation_binds_a_verified_specification()
    {
        var activated = await ProcurementGovernanceSpecification.CreateActivatedAsync(Options());
        Assert.NotNull(activated.Binding);
        Assert.True(activated.Binding!.Proofing.Verified);
        Assert.Contains("ProcurementGovernanceSpecificationVerifier", activated.Binding.Proofing.VerifiedAgainst);
        Assert.Equal("Procurement Compliance Owner", activated.Binding.EscalationPath);
        Assert.NotNull(activated.ActivatedAt);
    }

    [Fact]
    public async Task An_unverified_specification_is_never_activated()
    {
        var good = Spec();
        var bad = new Specification("Something Else", "1.0.0", good.ApprovedBy, good.PreNodes, good.Invariants, good.TerminalStates);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ProcurementGovernanceSpecification.ActivateAsync(bad, Options()));
        Assert.Null(bad.Binding);
        Assert.Null(bad.ActivatedAt);
    }

    [Fact]
    public void Invalid_options_cannot_build_a_specification()
    {
        Assert.Throws<ArgumentException>(() => ProcurementGovernanceSpecification.Create(new GovernancePolicyOptions { StockGammaThreshold = 0.5 }));
    }

    [Fact]
    public async Task Every_gate_fails_closed_for_a_missing_or_wrong_candidate()
    {
        var spec = Spec();
        foreach (var invariant in spec.Invariants)
        {
            Assert.False(await invariant.Rule(null));
            Assert.False(await invariant.Rule("not a candidate"));
        }

        foreach (var node in spec.PreNodes)
        {
            Assert.False((await node.Monitor(null)).Sufficient(node.GammaThreshold));
            Assert.False((await node.Monitor(42)).Sufficient(node.GammaThreshold));
        }
    }
}
