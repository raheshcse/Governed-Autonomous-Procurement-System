using Procurement.Core.Domain.Enums;
using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;
using Procurement.Governance.Specifications;
using SuperSemantics.Vsl;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Specifications;

/// <summary>
/// Phase 6.5. Runs the ACTIVATED VSL specification through the SDK's own gate compiler (PlainReferenceAdapter) via
/// <see cref="ProcurementGovernanceService"/> and checks the structured decision. No mocks of VSL or of the policies are used.
/// </summary>
public class ProcurementGovernanceServiceTests
{
    private static readonly GovernancePolicyOptions Opts = Options();

    private static GovernanceEvidenceCollector Collector() => new(new FixedClock(Now));

    private static async Task<ProcurementGovernanceService> ServiceAsync(GovernanceEvidenceCollector? collector = null)
    {
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(Opts);
        return new ProcurementGovernanceService(spec, Opts, collector ?? Collector());
    }

    private static async Task<GovernanceDecision> DecideAsync(GovernanceCandidate candidate) =>
        await (await ServiceAsync()).EvaluateAsync(candidate);

    private static GovernanceCandidate AllGood() => Candidate();

    private static void AssertOnlyFailed(GovernanceDecision decision, params string[] codes)
    {
        Assert.Equal(codes.OrderBy(c => c), decision.FailedConditions.Select(c => c.Code).OrderBy(c => c));
        Assert.Equal(GovernanceDecisionKind.Denied, decision.Kind);
        Assert.False(decision.IsAllowed);
        Assert.Null(decision.TerminalStateName);
    }

    // ---------- A. specification registration ----------

    [Fact]
    public async Task The_activated_specification_contains_all_six_conditions_once_with_their_identifiers()
    {
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(Opts);

        Assert.NotNull(spec.ActivatedAt);
        Assert.Equal(
            new[] { GovernancePolicyNames.SupplierEligibility, GovernancePolicyNames.ProductRelevance, GovernancePolicyNames.ProposalIntegrity, GovernancePolicyNames.DataValidity }.OrderBy(x => x),
            spec.Invariants.Select(i => i.Name).OrderBy(x => x));
        Assert.Equal(
            new[] { GovernancePolicyNames.BudgetHeadroom, GovernancePolicyNames.StockHeadroom }.OrderBy(x => x),
            spec.PreNodes.Select(n => n.Name).OrderBy(x => x));
        Assert.Equal(spec.Invariants.Count, spec.Invariants.Select(i => i.Name).Distinct().Count());
        Assert.Equal(6, ProcurementGovernanceService.ConditionIds.Distinct().Count());
        Assert.All(ProcurementGovernanceService.ConditionIds, id => Assert.True(
            spec.Invariants.Any(i => i.Name == id) ^ spec.PreNodes.Any(n => n.Name == id)));
    }

    [Fact]
    public async Task A_draft_specification_is_refused()
    {
        var draft = ProcurementGovernanceSpecification.Create(Opts);
        Assert.Null(draft.ActivatedAt);
        Assert.Throws<InvalidOperationException>(() => new ProcurementGovernanceService(draft, Opts, Collector()));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task A_specification_missing_a_required_gate_is_refused()
    {
        var full = ProcurementGovernanceSpecification.Create(Opts);
        var incomplete = new Specification(
            full.Name, full.Version, full.ApprovedBy, full.PreNodes, full.Invariants.Where(i => i.Name != GovernancePolicyNames.DataValidity), full.TerminalStates);
        var active = incomplete.WithBinding(new Binding(new Proofing(true, "test"), ProcurementGovernanceSpecification.EscalationRole)).Activate();

        Assert.Throws<InvalidOperationException>(() => new ProcurementGovernanceService(active, Opts, Collector()));
        await Task.CompletedTask;
    }

    [Fact]
    public async Task The_service_executes_the_specification_it_was_given()
    {
        var service = await ServiceAsync();
        Assert.Equal(ProcurementGovernanceSpecification.Name, service.Specification.Name);
        Assert.NotNull(service.Specification.ActivatedAt);
    }

    // ---------- D1 / D13. all conditions pass ----------

    [Fact]
    public async Task All_conditions_pass_and_the_decision_is_allowed()
    {
        var decision = await DecideAsync(AllGood());

        Assert.True(decision.IsAllowed);
        Assert.Equal(GovernanceDecisionKind.Allowed, decision.Kind);
        Assert.Equal(6, decision.Conditions.Count);
        Assert.All(decision.Conditions, c =>
        {
            Assert.True(c.Passed);
            Assert.Equal(PolicyOutcome.Allowed, c.Outcome);
            Assert.Empty(c.Findings);
            Assert.Null(c.VslReason);
            Assert.Null(c.TerminalStateName);
        });
        Assert.Equal(new[] { "INV-03", "INV-01", "INV-02", "INV-04", "PRE-01", "PRE-02" }, decision.Conditions.Select(c => c.Code));
        Assert.Equal("run-1", decision.RunId);
        Assert.Equal(Now, decision.EvaluatedAt);
        Assert.All(decision.EvidenceAvailability, a => Assert.True(a.Available));
        Assert.NotNull(decision.Condition("PRE-01").GammaHat);
        Assert.NotNull(decision.Condition("PRE-02").GammaHat);
    }

    // ---------- B. invariants ----------

    [Theory]
    [InlineData(SupplierComplianceStatus.Pending)]
    [InlineData(SupplierComplianceStatus.Suspended)]
    [InlineData(SupplierComplianceStatus.Blocked)]
    public async Task INV_01_ineligible_supplier_is_denied(SupplierComplianceStatus status)
    {
        var p = Proposal();
        var decision = await DecideAsync(Candidate(p, Bundle(p) with { Supplier = Avail(Supplier(p, status)) }));

        AssertOnlyFailed(decision, "INV-01");
        Assert.Equal(PolicyOutcome.Denied, decision.Condition("INV-01").Outcome);
        Assert.NotEmpty(decision.Condition("INV-01").Findings);
        Assert.False(string.IsNullOrWhiteSpace(decision.Condition("INV-01").VslReason));
    }

    [Fact]
    public async Task INV_01_missing_supplier_evidence_fails_closed()
    {
        var p = Proposal();
        var decision = await DecideAsync(Candidate(p, Bundle(p) with { Supplier = Missing<SupplierEligibilityEvidence>() }));

        Assert.False(decision.Condition("INV-01").Passed);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, decision.Condition("INV-01").Outcome);
        Assert.False(decision.IsAllowed);
        Assert.Null(decision.TerminalStateName);
        Assert.False(decision.EvidenceAvailability.Single(a => a.Name == "supplier").Available);
    }

    [Fact]
    public async Task INV_02_irrelevant_product_is_denied()
    {
        var p = Proposal();
        var decision = await DecideAsync(Candidate(p, Bundle(p) with { Relevance = Avail(Relevance(p, relevant: false)) }));
        AssertOnlyFailed(decision, "INV-02");
    }

    [Fact]
    public async Task INV_02_missing_relevance_evidence_fails_closed()
    {
        var p = Proposal();
        var decision = await DecideAsync(Candidate(p, Bundle(p) with { Relevance = Missing<ProductRelevanceEvidence>() }));
        Assert.False(decision.Condition("INV-02").Passed);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, decision.Condition("INV-02").Outcome);
        Assert.Null(decision.TerminalStateName);
    }

    [Fact]
    public async Task INV_03_altered_proposal_is_denied_without_a_terminal_state()
    {
        var original = Proposal();
        var tampered = original with { TotalCents = 1 };
        var decision = await DecideAsync(new GovernanceCandidate(ProposalHasher.Seal(original), tampered, Bundle(tampered), Now));

        Assert.False(decision.Condition("INV-03").Passed);
        Assert.Equal(GovernanceDecisionKind.Denied, decision.Kind);
        Assert.Null(decision.TerminalStateName);
        Assert.Null(decision.Condition("INV-03").TerminalStateName);
    }

    [Fact]
    public async Task INV_03_missing_or_malformed_seal_is_denied_without_a_terminal_state()
    {
        var p = Proposal();
        foreach (var hash in new string?[] { null, "", "not-a-hash" })
        {
            var decision = await DecideAsync(new GovernanceCandidate(new SealedProposal(p, hash), p, Bundle(p), Now));
            Assert.False(decision.Condition("INV-03").Passed);
            Assert.Equal(GovernanceDecisionKind.Denied, decision.Kind);
            Assert.Null(decision.TerminalStateName);
        }
    }

    [Fact]
    public async Task INV_04_incomplete_data_is_denied_or_fails_closed()
    {
        var p = Proposal() with { Quantity = null, Currency = "" };
        var decision = await DecideAsync(Candidate(p, Bundle(p)));

        Assert.False(decision.Condition("INV-04").Passed);
        Assert.NotEmpty(decision.Condition("INV-04").Findings);
        Assert.Equal(GovernanceDecisionKind.Denied, decision.Kind);
    }

    [Fact]
    public async Task INV_04_stale_evidence_is_not_trusted()
    {
        var p = Proposal();
        var decision = await DecideAsync(Candidate(p, Bundle(p) with { StockOnHand = Avail(OnHand(p, age: TimeSpan.FromHours(1))) }));
        Assert.False(decision.Condition("INV-04").Passed);
        Assert.False(decision.Condition("PRE-02").Passed);
    }

    // ---------- C. preconditions ----------

    [Fact]
    public async Task PRE_01_exactly_1_10_is_denied_and_just_above_is_allowed()
    {
        var service = await ServiceAsync();
        var at = await service.EvaluateAsync(WithBudget(allocated: 21_000, committed: 10_000, totalCents: 10_000));
        var above = await service.EvaluateAsync(WithBudget(allocated: 21_001, committed: 10_000, totalCents: 10_000));

        Assert.False(at.Condition("PRE-01").Passed);
        Assert.Equal(PolicyOutcome.Denied, at.Condition("PRE-01").Outcome);
        Assert.Equal(1.10, at.Condition("PRE-01").GammaHat!.Value, 10);
        Assert.True(above.Condition("PRE-01").Passed);
    }

    [Fact]
    public async Task PRE_01_unknown_budget_evidence_fails_closed()
    {
        var p = Proposal();
        var decision = await DecideAsync(Candidate(p, Bundle(p) with { BudgetCommitments = Missing<BudgetCommitmentEvidence>() }));

        Assert.False(decision.Condition("PRE-01").Passed);
        Assert.Null(decision.Condition("PRE-01").GammaHat);
        Assert.False(decision.EvidenceAvailability.Single(a => a.Name == "budget_commitments").Available);
    }

    [Fact]
    public async Task PRE_02_exactly_1_10_is_denied_and_just_above_is_allowed()
    {
        var service = await ServiceAsync();
        var at = await service.EvaluateAsync(WithStock(onHand: 11, reserved: 0, quantity: 10));
        var above = await service.EvaluateAsync(WithStock(onHand: 12, reserved: 0, quantity: 10));

        Assert.False(at.Condition("PRE-02").Passed);
        Assert.True(above.Condition("PRE-02").Passed);
    }

    [Fact]
    public async Task PRE_02_unknown_stock_evidence_fails_closed()
    {
        var p = Proposal();
        var decision = await DecideAsync(Candidate(p, Bundle(p) with { StockReservations = Missing<StockReservationEvidence>() }));
        Assert.False(decision.Condition("PRE-02").Passed);
        Assert.Null(decision.Condition("PRE-02").GammaHat);
    }

    [Fact]
    public async Task PRE_02_unit_mismatch_is_not_allowed()
    {
        var p = Proposal();
        var decision = await DecideAsync(Candidate(p, Bundle(p) with { StockOnHand = Avail(OnHand(p, 1000) with { UnitOfMeasure = "box" }) }));

        Assert.False(decision.Condition("PRE-02").Passed);
        Assert.Contains(decision.Condition("PRE-02").Findings, f => f.Code == "stock.unit_mismatch");
    }

    // ---------- D. full specification ----------

    [Fact]
    public async Task INV_03_alone_fails() 
    {
        var p = Proposal();
        var decision = await DecideAsync(new GovernanceCandidate(new SealedProposal(p, null), p, Bundle(p), Now));
        AssertOnlyFailed(decision, "INV-03");
    }

    [Fact]
    public async Task PRE_01_alone_fails() =>
        AssertOnlyFailed(await DecideAsync(WithBudget(21_000, 10_000, 10_000)), "PRE-01");

    [Fact]
    public async Task PRE_02_alone_fails() =>
        AssertOnlyFailed(await DecideAsync(WithStock(11, 0, 10)), "PRE-02");

    [Fact]
    public async Task Multiple_failures_are_all_reported_and_a_passing_precondition_does_not_compensate()
    {
        var p = Proposal();
        var bundle = Bundle(p) with
        {
            Supplier = Avail(Supplier(p, SupplierComplianceStatus.Blocked)),
            Relevance = Avail(Relevance(p, relevant: false)),
        };
        var decision = await DecideAsync(Candidate(p, bundle));

        AssertOnlyFailed(decision, "INV-01", "INV-02");
        Assert.True(decision.Condition("PRE-01").Passed);
        Assert.True(decision.Condition("PRE-02").Passed);
        Assert.False(decision.IsAllowed);
    }

    [Fact]
    public async Task Everything_failing_still_evaluates_all_six_conditions_and_enters_no_terminal_state()
    {
        var decision = await DecideAsync(Candidate(Proposal(), GovernanceEvidenceBundle.Unavailable("test")));

        Assert.Equal(6, decision.Conditions.Count);
        Assert.All(decision.Conditions.Where(c => c.Code != "INV-03"), c => Assert.False(c.Passed));
        Assert.Equal(GovernanceDecisionKind.Denied, decision.Kind);
        Assert.Null(decision.TerminalStateName);
        Assert.All(decision.EvidenceAvailability, a => Assert.False(a.Available));
    }

    // ---------- evidence provider failure ----------

    private sealed class ThrowingStock : IStockEvidenceProvider
    {
        public Task<StockOnHandEvidence?> GetOnHandAsync(int supplierId, int productId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("secret connection string server=x;password=hunter2");

        public Task<StockReservationEvidence?> GetReservationsAsync(int supplierId, int productId, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("secret");
    }

    [Fact]
    public async Task A_failing_evidence_provider_denies_ordinarily_and_leaks_no_exception_text()
    {
        var collector = new GovernanceEvidenceCollector(new FixedClock(Now), stockProvider: new ThrowingStock());
        var service = await ServiceAsync(collector);

        var decision = await service.EvaluateAsync(Proposal());

        Assert.False(decision.Condition("PRE-02").Passed);
        Assert.Equal(GovernanceDecisionKind.Denied, decision.Kind);
        Assert.Null(decision.TerminalStateName);
        var unavailable = decision.EvidenceAvailability.Single(a => a.Name == "stock_on_hand");
        Assert.False(unavailable.Available);
        Assert.Contains("InvalidOperationException", unavailable.Reason);
        Assert.DoesNotContain("hunter2", System.Text.Json.JsonSerializer.Serialize(decision));
    }

    [Fact]
    public async Task Evaluating_a_proposal_collects_evidence_first_and_correlates_the_run()
    {
        var service = await ServiceAsync();
        var decision = await service.EvaluateAsync(Proposal());

        Assert.Equal("run-1", decision.RunId);
        Assert.Equal(1, decision.ProductId);
        Assert.False(decision.IsAllowed); // no providers configured: everything fails closed
        Assert.Null(decision.TerminalStateName);
    }

    [Fact]
    public async Task Cancellation_propagates()
    {
        var service = await ServiceAsync();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.EvaluateAsync(AllGood(), cts.Token));
    }

    // ---------- gate and policy agree ----------

    [Fact]
    public async Task A_spec_built_with_different_options_than_the_service_fails_closed_on_disagreement()
    {
        // The specification uses a lenient threshold; the service's policies use the strict default. They disagree for Gamma 1.05.
        var lenient = new GovernancePolicyOptions { BudgetGammaThreshold = 1.01 };
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(lenient);
        var service = new ProcurementGovernanceService(spec, Opts, Collector());

        var decision = await service.EvaluateAsync(WithBudget(allocated: 20_500, committed: 10_000, totalCents: 10_000));

        Assert.False(decision.Condition("PRE-01").Passed);
        Assert.Contains(decision.Condition("PRE-01").Findings, f => f.Code == "governance.gate_policy_inconsistent");
        Assert.False(decision.IsAllowed);
    }

    [Fact]
    public async Task The_service_never_reports_a_terminal_state_for_any_ordinary_scenario()
    {
        var service = await ServiceAsync();
        foreach (var scenario in VslGateScenarios())
        {
            var decision = await service.EvaluateAsync(scenario);
            Assert.NotEqual(GovernanceDecisionKind.TerminalState, decision.Kind);
            Assert.Null(decision.TerminalStateName);
        }
    }

    private static IEnumerable<GovernanceCandidate> VslGateScenarios()
    {
        var p = Proposal();
        var good = Bundle(p);
        yield return Candidate(p, good);
        yield return Candidate(p, good with { Supplier = Avail(Supplier(p, SupplierComplianceStatus.Blocked)) });
        yield return Candidate(p, good with { Relevance = Avail(Relevance(p, false)) });
        yield return new GovernanceCandidate(ProposalHasher.Seal(p), p with { Quantity = 99 }, good, Now);
        yield return new GovernanceCandidate(new SealedProposal(p, null), p, good, Now);
        yield return Candidate(p, GovernanceEvidenceBundle.Unavailable("x"));
        yield return WithBudget(21_000, 10_000, 10_000);
        yield return WithStock(11, 0, 10);
    }

    [Fact]
    public async Task The_decision_equals_the_policy_decision_for_every_scenario()
    {
        var service = await ServiceAsync();
        foreach (var scenario in VslGateScenarios())
        {
            var decision = await service.EvaluateAsync(scenario);
            Assert.Equal(new SupplierEligibilityPolicy(Opts).Evaluate(scenario).IsAllowed, decision.Condition("INV-01").Passed);
            Assert.Equal(new ProductRelevancePolicy(Opts).Evaluate(scenario).IsAllowed, decision.Condition("INV-02").Passed);
            Assert.Equal(new ProposalIntegrityPolicy().Evaluate(scenario).IsAllowed, decision.Condition("INV-03").Passed);
            Assert.Equal(new DataValidityPolicy(Opts).Evaluate(scenario).IsAllowed, decision.Condition("INV-04").Passed);
            Assert.Equal(new BudgetHeadroomPolicy(Opts).Evaluate(scenario).IsAllowed, decision.Condition("PRE-01").Passed);
            Assert.Equal(new StockHeadroomPolicy(Opts).Evaluate(scenario).IsAllowed, decision.Condition("PRE-02").Passed);
        }
    }

    // ---------- Phase 6.5 completion: RunId handling ----------

    [Fact]
    public async Task A_valid_run_id_is_preserved_in_the_decision()
    {
        var decision = await DecideAsync(AllGood());
        Assert.Equal("run-1", decision.RunId);
        Assert.DoesNotContain(decision.Condition("INV-04").Findings, f => f.Code == "proposal.run_id_missing");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task A_missing_run_id_is_reported_not_invented_and_the_proposal_is_not_allowed(string? runId)
    {
        var p = Proposal() with { RunId = runId };
        var decision = await DecideAsync(Candidate(p, Bundle(p)));

        Assert.Equal(runId, decision.RunId); // exactly as the proposal carried it: never replaced by a made-up value
        Assert.False(decision.IsAllowed);
        Assert.False(decision.Condition("INV-04").Passed);
        Assert.Contains(decision.Condition("INV-04").Findings, f => f.Code == "proposal.run_id_missing");
        Assert.Null(decision.TerminalStateName);
    }

    [Fact]
    public async Task Evaluating_a_proposal_without_a_run_id_does_not_throw()
    {
        var service = await ServiceAsync();
        var decision = await service.EvaluateAsync(Proposal() with { RunId = null });
        Assert.Null(decision.RunId);
        Assert.Equal(GovernanceDecisionKind.Denied, decision.Kind);
    }

    // ---------- Phase 6.5 completion: duplicate policy evaluation is deterministic and safe ----------

    [Fact]
    public async Task Evaluating_the_same_candidate_repeatedly_gives_identical_decisions()
    {
        var service = await ServiceAsync();
        var candidate = AllGood();
        var first = await service.EvaluateAsync(candidate);
        var second = await service.EvaluateAsync(candidate);

        Assert.Equal(first.Kind, second.Kind);
        Assert.Equal(
            first.Conditions.Select(c => (c.Code, c.Passed, c.Outcome, c.GammaHat)),
            second.Conditions.Select(c => (c.Code, c.Passed, c.Outcome, c.GammaHat)));
    }

    [Fact]
    public async Task Concurrent_evaluations_on_one_service_do_not_interfere()
    {
        var service = await ServiceAsync();
        var good = AllGood();
        var bad = WithStock(11, 0, 10);

        var tasks = Enumerable.Range(0, 32)
            .Select(i => service.EvaluateAsync(i % 2 == 0 ? good : bad))
            .ToArray();
        var decisions = await Task.WhenAll(tasks);

        for (var i = 0; i < decisions.Length; i++)
        {
            Assert.Equal(i % 2 == 0 ? GovernanceDecisionKind.Allowed : GovernanceDecisionKind.Denied, decisions[i].Kind);
        }
    }
}
