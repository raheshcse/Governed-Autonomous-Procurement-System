using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Specifications;
using SuperSemantics.Vsl;
using SuperSemantics.Vsl.Conformance;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Integration;

/// <summary>
/// Runs the real VSL gates (compiled by the VSL reference adapter) built from the real governance specification, and checks that the
/// gate decision is always the same as the policy decision.
/// </summary>
public class VslGateIntegrationTests
{
    private static readonly GovernancePolicyOptions Opts = Options();

    private static readonly Specification Spec = ProcurementGovernanceSpecification.Create(Opts);

    private static CompiledGate InvariantGate(string name) =>
        new PlainReferenceAdapter().CompileInvariant(Spec.Invariants.Single(i => i.Name == name));

    private static CompiledGate PreGate(string name) =>
        new PlainReferenceAdapter().CompilePreNode(Spec.PreNodes.Single(n => n.Name == name));

    private static async Task<bool> Passes(CompiledGate gate, object? candidate)
    {
        try
        {
            await gate(candidate);
            return true;
        }
        catch (InvariantViolationException)
        {
            return false;
        }
        catch (AutomationDeniedException)
        {
            return false;
        }
    }

    [Fact]
    public async Task Valid_candidate_passes_every_gate()
    {
        var candidate = Candidate();
        foreach (var invariant in Spec.Invariants)
        {
            await new PlainReferenceAdapter().CompileInvariant(invariant)(candidate);
        }

        foreach (var node in Spec.PreNodes)
        {
            await new PlainReferenceAdapter().CompilePreNode(node)(candidate);
        }
    }

    [Theory]
    [InlineData(SupplierComplianceStatus.Pending)]
    [InlineData(SupplierComplianceStatus.Suspended)]
    [InlineData(SupplierComplianceStatus.Blocked)]
    public async Task Supplier_gate_blocks_suppliers_that_are_not_approved(SupplierComplianceStatus status)
    {
        var p = Proposal();
        var candidate = Candidate(p, Bundle(p) with { Supplier = Avail(Supplier(p, status)) });
        var ex = await Assert.ThrowsAsync<InvariantViolationException>(() => InvariantGate(GovernancePolicyNames.SupplierEligibility)(candidate));
        Assert.Null(ex.TerminalStateName);
    }

    [Fact]
    public async Task Relevance_gate_blocks_an_irrelevant_product()
    {
        var p = Proposal();
        var candidate = Candidate(p, Bundle(p) with { Relevance = Avail(Relevance(p, relevant: false)) });
        var ex = await Assert.ThrowsAsync<InvariantViolationException>(() => InvariantGate(GovernancePolicyNames.ProductRelevance)(candidate));
        Assert.Null(ex.TerminalStateName);
    }

    [Fact]
    public async Task Integrity_gate_blocks_a_modified_proposal_without_entering_a_terminal_state()
    {
        var original = Proposal();
        var tampered = original with { TotalCents = 1 };
        var candidate = new GovernanceCandidate(ProposalHasher.Seal(original), tampered, Bundle(tampered), Now);

        var ex = await Assert.ThrowsAsync<InvariantViolationException>(() => InvariantGate(GovernancePolicyNames.ProposalIntegrity)(candidate));
        Assert.Null(ex.TerminalStateName);
    }

    [Fact]
    public async Task Data_validity_gate_blocks_missing_evidence()
    {
        var candidate = Candidate(Proposal(), GovernanceEvidenceBundle.Unavailable("test"));
        var ex = await Assert.ThrowsAsync<InvariantViolationException>(() => InvariantGate(GovernancePolicyNames.DataValidity)(candidate));
        Assert.Null(ex.TerminalStateName);
    }

    [Fact]
    public async Task Budget_gate_denies_exactly_1_10_and_allows_just_above()
    {
        var gate = PreGate(GovernancePolicyNames.BudgetHeadroom);
        await Assert.ThrowsAsync<AutomationDeniedException>(() => gate(WithBudget(allocated: 21_000, committed: 10_000, totalCents: 10_000)));
        await gate(WithBudget(allocated: 21_001, committed: 10_000, totalCents: 10_000));
    }

    [Fact]
    public async Task Stock_gate_denies_exactly_1_10_and_allows_just_above()
    {
        var gate = PreGate(GovernancePolicyNames.StockHeadroom);
        await Assert.ThrowsAsync<AutomationDeniedException>(() => gate(WithStock(onHand: 11, reserved: 0, quantity: 10)));
        await gate(WithStock(onHand: 12, reserved: 0, quantity: 10));
    }

    [Fact]
    public async Task Pre_gates_deny_when_gamma_cannot_be_computed()
    {
        var p = Proposal();
        var noBudget = Candidate(p, Bundle(p) with { BudgetCommitments = Missing<BudgetCommitmentEvidence>() });
        var noStock = Candidate(p, Bundle(p) with { StockReservations = Missing<StockReservationEvidence>() });
        await Assert.ThrowsAsync<AutomationDeniedException>(() => PreGate(GovernancePolicyNames.BudgetHeadroom)(noBudget));
        await Assert.ThrowsAsync<AutomationDeniedException>(() => PreGate(GovernancePolicyNames.StockHeadroom)(noStock));
    }

    [Fact]
    public async Task Gates_deny_a_null_or_wrongly_typed_candidate()
    {
        foreach (var invariant in Spec.Invariants)
        {
            Assert.False(await Passes(new PlainReferenceAdapter().CompileInvariant(invariant), null));
            Assert.False(await Passes(new PlainReferenceAdapter().CompileInvariant(invariant), "text"));
        }

        foreach (var node in Spec.PreNodes)
        {
            Assert.False(await Passes(new PlainReferenceAdapter().CompilePreNode(node), null));
            Assert.False(await Passes(new PlainReferenceAdapter().CompilePreNode(node), 5));
        }
    }

    public static IEnumerable<object[]> Scenarios()
    {
        var p = Proposal();
        var good = Bundle(p);
        yield return new object[] { "valid", Candidate(p, good) };
        yield return new object[] { "pending supplier", Candidate(p, good with { Supplier = Avail(Supplier(p, SupplierComplianceStatus.Pending)) }) };
        yield return new object[] { "no supplier evidence", Candidate(p, good with { Supplier = Missing<SupplierEligibilityEvidence>() }) };
        yield return new object[] { "irrelevant", Candidate(p, good with { Relevance = Avail(Relevance(p, false)) }) };
        yield return new object[] { "tampered", new GovernanceCandidate(ProposalHasher.Seal(p), p with { Quantity = 99 }, good, Now) };
        yield return new object[] { "no seal", new GovernanceCandidate(new SealedProposal(p, null), p, good, Now) };
        yield return new object[] { "stale stock", Candidate(p, good with { StockOnHand = Avail(OnHand(p, age: TimeSpan.FromHours(1))) }) };
        yield return new object[] { "tight budget", WithBudget(21_000, 10_000, 10_000) };
        yield return new object[] { "ok budget", WithBudget(21_001, 10_000, 10_000) };
        yield return new object[] { "tight stock", WithStock(11, 0, 10) };
        yield return new object[] { "ok stock", WithStock(12, 0, 10) };
        yield return new object[] { "nothing", Candidate(p, GovernanceEvidenceBundle.Unavailable("test")) };
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task Gate_decision_equals_policy_decision_in_every_scenario(string scenario, GovernanceCandidate candidate)
    {
        var supplier = new SupplierEligibilityPolicy(Opts).Evaluate(candidate).IsAllowed;
        var relevance = new ProductRelevancePolicy(Opts).Evaluate(candidate).IsAllowed;
        var integrity = new ProposalIntegrityPolicy().Evaluate(candidate).IsAllowed;
        var validity = new DataValidityPolicy(Opts).Evaluate(candidate).IsAllowed;
        var budget = new BudgetHeadroomPolicy(Opts).Evaluate(candidate).IsAllowed;
        var stock = new StockHeadroomPolicy(Opts).Evaluate(candidate).IsAllowed;

        Assert.True(supplier == await Passes(InvariantGate(GovernancePolicyNames.SupplierEligibility), candidate), scenario + ": supplier");
        Assert.True(relevance == await Passes(InvariantGate(GovernancePolicyNames.ProductRelevance), candidate), scenario + ": relevance");
        Assert.True(integrity == await Passes(InvariantGate(GovernancePolicyNames.ProposalIntegrity), candidate), scenario + ": integrity");
        Assert.True(validity == await Passes(InvariantGate(GovernancePolicyNames.DataValidity), candidate), scenario + ": validity");
        Assert.True(budget == await Passes(PreGate(GovernancePolicyNames.BudgetHeadroom), candidate), scenario + ": budget");
        Assert.True(stock == await Passes(PreGate(GovernancePolicyNames.StockHeadroom), candidate), scenario + ": stock");
    }
}
