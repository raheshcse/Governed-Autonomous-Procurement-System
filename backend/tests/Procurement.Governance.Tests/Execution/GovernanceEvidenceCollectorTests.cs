using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Execution;

public class GovernanceEvidenceCollectorTests
{
    private sealed class FakeSupplier : ISupplierEvidenceProvider
    {
        public Func<SupplierEligibilityEvidence?>? Result { get; init; }

        public Task<SupplierEligibilityEvidence?> GetSupplierEvidenceAsync(int supplierId, int productId, CancellationToken cancellationToken) =>
            Task.FromResult(Result?.Invoke());
    }

    private sealed class FakeRelevance : IProductRelevanceEvaluator
    {
        public ProductRelevanceQuery? Seen { get; private set; }

        public Func<ProductRelevanceEvidence?>? Result { get; init; }

        public Task<ProductRelevanceEvidence?> EvaluateAsync(ProductRelevanceQuery query, CancellationToken cancellationToken)
        {
            Seen = query;
            return Task.FromResult(Result?.Invoke());
        }
    }

    private sealed class FakeBudget : IBudgetEvidenceProvider
    {
        public Func<BudgetAllocationEvidence?>? Allocation { get; init; }

        public Func<BudgetCommitmentEvidence?>? Commitments { get; init; }

        public Task<BudgetAllocationEvidence?> GetAllocationAsync(string costCentreCode, DateOnly asOf, CancellationToken cancellationToken) =>
            Task.FromResult(Allocation?.Invoke());

        public Task<BudgetCommitmentEvidence?> GetCommitmentsAsync(string costCentreCode, DateOnly asOf, CancellationToken cancellationToken) =>
            Task.FromResult(Commitments?.Invoke());
    }

    private sealed class FakeStock : IStockEvidenceProvider
    {
        public Func<StockOnHandEvidence?>? OnHand { get; init; }

        public Func<StockReservationEvidence?>? Reservations { get; init; }

        public Task<StockOnHandEvidence?> GetOnHandAsync(int supplierId, int productId, CancellationToken cancellationToken) =>
            Task.FromResult(OnHand?.Invoke());

        public Task<StockReservationEvidence?> GetReservationsAsync(int supplierId, int productId, CancellationToken cancellationToken) =>
            Task.FromResult(Reservations?.Invoke());
    }

    private static GovernanceEvidenceCollector Full(GovernanceProposal p, FakeRelevance? relevance = null) => new(
        new FixedClock(Now),
        new FakeSupplier { Result = () => Supplier(p) },
        relevance ?? new FakeRelevance { Result = () => Relevance(p) },
        new FakeBudget { Allocation = () => Allocation(p), Commitments = () => Commitments(p) },
        new FakeStock { OnHand = () => OnHand(p), Reservations = () => Reservations(p) },
        new NoOrders());

    [Fact]
    public async Task All_providers_configured_gives_available_evidence_and_a_valid_seal()
    {
        var p = Proposal();
        var candidate = await Full(p).PrepareAsync(p);

        Assert.True(candidate.Evidence.Supplier.IsAvailable);
        Assert.True(candidate.Evidence.Relevance.IsAvailable);
        Assert.True(candidate.Evidence.BudgetAllocation.IsAvailable);
        Assert.True(candidate.Evidence.BudgetCommitments.IsAvailable);
        Assert.True(candidate.Evidence.StockOnHand.IsAvailable);
        Assert.True(candidate.Evidence.StockReservations.IsAvailable);
        Assert.True(candidate.Evidence.ProposalUse.IsAvailable);
        Assert.Equal(ProposalHasher.Compute(p), candidate.Sealed.Hash);
        Assert.Equal(Now, candidate.EvaluatedAt);
        Assert.True(new ProposalIntegrityPolicy().Evaluate(candidate).IsAllowed);
    }

    [Fact]
    public async Task No_providers_configured_gives_unavailable_evidence_and_every_dependent_policy_fails_closed()
    {
        var p = Proposal();
        var candidate = await new GovernanceEvidenceCollector(new FixedClock(Now)).PrepareAsync(p);

        Assert.False(candidate.Evidence.Supplier.IsAvailable);
        var o = Options();
        Assert.False(new SupplierEligibilityPolicy(o).Evaluate(candidate).IsAllowed);
        Assert.False(new ProductRelevancePolicy(o).Evaluate(candidate).IsAllowed);
        Assert.False(new BudgetHeadroomPolicy(o).Evaluate(candidate).IsAllowed);
        Assert.False(new StockHeadroomPolicy(o).Evaluate(candidate).IsAllowed);
        Assert.False(new DataValidityPolicy(o).Evaluate(candidate).IsAllowed);
        Assert.Equal(ProposalHasher.Compute(p), candidate.Sealed.Hash);
        Assert.False(new ProposalIntegrityPolicy().Evaluate(candidate).IsAllowed); // unchanged, but nobody could say whether it already has an order
    }

    [Fact]
    public async Task Provider_returning_null_is_unavailable_not_a_default_value()
    {
        var p = Proposal();
        var collector = new GovernanceEvidenceCollector(
            new FixedClock(Now),
            new FakeSupplier { Result = () => null },
            budgetProvider: new FakeBudget { Allocation = () => Allocation(p), Commitments = () => null });
        var candidate = await collector.PrepareAsync(p);

        Assert.False(candidate.Evidence.Supplier.IsAvailable);
        Assert.Contains("returned no evidence", candidate.Evidence.Supplier.UnavailableReason);
        Assert.True(candidate.Evidence.BudgetAllocation.IsAvailable);
        Assert.False(candidate.Evidence.BudgetCommitments.IsAvailable);
    }

    [Fact]
    public async Task Provider_that_throws_is_unavailable_and_the_message_is_not_copied()
    {
        var p = Proposal();
        var collector = new GovernanceEvidenceCollector(
            new FixedClock(Now),
            new FakeSupplier { Result = () => throw new InvalidOperationException("secret-connection-string") });
        var candidate = await collector.PrepareAsync(p);

        Assert.False(candidate.Evidence.Supplier.IsAvailable);
        Assert.Contains(nameof(InvalidOperationException), candidate.Evidence.Supplier.UnavailableReason);
        Assert.DoesNotContain("secret-connection-string", candidate.Evidence.Supplier.UnavailableReason);
    }

    [Fact]
    public async Task Cancellation_propagates_instead_of_becoming_evidence()
    {
        var p = Proposal();
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var collector = new GovernanceEvidenceCollector(
            new FixedClock(Now),
            new CancellingSupplier());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => collector.PrepareAsync(p, cts.Token));
    }

    private sealed class CancellingSupplier : ISupplierEvidenceProvider
    {
        public Task<SupplierEligibilityEvidence?> GetSupplierEvidenceAsync(int supplierId, int productId, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult<SupplierEligibilityEvidence?>(null);
        }
    }

    [Fact]
    public async Task Relevance_query_carries_the_run_product_and_original_request_item()
    {
        var p = Proposal();
        var relevance = new FakeRelevance { Result = () => Relevance(p) };
        await Full(p, relevance).PrepareAsync(p);

        Assert.NotNull(relevance.Seen);
        Assert.Equal("run-1", relevance.Seen!.RunId);
        Assert.Equal(1, relevance.Seen.ProductId);
        Assert.Equal("safety helmets", relevance.Seen.ItemDescription);
    }

    [Fact]
    public async Task Missing_cost_centre_means_budget_providers_are_not_called_with_a_guess()
    {
        var p = Proposal() with { CostCentreCode = null };
        var candidate = await Full(p).PrepareAsync(p);
        Assert.False(candidate.Evidence.BudgetAllocation.IsAvailable);
        Assert.False(candidate.Evidence.BudgetCommitments.IsAvailable);
        Assert.Contains("no cost centre", candidate.Evidence.BudgetAllocation.UnavailableReason);
    }

    [Fact]
    public async Task Unrepresentable_text_gets_no_hash_and_integrity_is_denied_without_a_terminal_state()
    {
        var p = Proposal() with { ProductName = "bad\uD800" };
        var candidate = await Full(p).PrepareAsync(p);
        Assert.Null(candidate.Sealed.Hash);
        var result = new ProposalIntegrityPolicy().Evaluate(candidate);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("integrity.seal_malformed"));
        Assert.Null(result.TerminalState);
    }

    [Fact]
    public async Task Evidence_for_an_approved_supplier_flows_through_to_an_allowed_policy_result()
    {
        var p = Proposal();
        var candidate = await Full(p).PrepareAsync(p);
        Assert.True(new SupplierEligibilityPolicy(Options()).Evaluate(candidate).IsAllowed);
        Assert.True(new BudgetHeadroomPolicy(Options()).Evaluate(candidate).IsAllowed);
        Assert.True(new StockHeadroomPolicy(Options()).Evaluate(candidate).IsAllowed);
        Assert.True(new DataValidityPolicy(Options()).Evaluate(candidate).IsAllowed);
    }
}
