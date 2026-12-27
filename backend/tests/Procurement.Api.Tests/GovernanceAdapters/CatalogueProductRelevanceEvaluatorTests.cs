using Procurement.Api.Agent;
using Procurement.Api.GovernanceAdapters;
using Procurement.Api.Tests.Agent;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;

namespace Procurement.Api.Tests.GovernanceAdapters;

public class CatalogueProductRelevanceEvaluatorTests
{
    private static readonly DateTimeOffset Now = new(2026, 6, 15, 2, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock : IGovernanceClock
    {
        public DateTimeOffset UtcNow => Now;
    }

    private static CatalogueProductRelevanceEvaluator Evaluator() => new(new FakeCatalogueQueries(), new FixedClock());

    [Fact]
    public async Task Relevant_product_gives_relevant_correlated_evidence()
    {
        var evidence = await Evaluator().EvaluateAsync(new ProductRelevanceQuery("run-1", 1, "safety helmets"), CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.True(evidence!.IsRelevant);
        Assert.Equal("run-1", evidence.RunId);
        Assert.Equal(1, evidence.ProductId);
        Assert.Equal("safety helmets", evidence.ItemDescription);
        Assert.Equal(CatalogueProductRelevanceEvaluator.SourceName, evidence.Metadata!.Source);
        Assert.Equal(Now, evidence.Metadata.ObservedAt);
    }

    [Fact]
    public async Task Irrelevant_product_gives_not_relevant_evidence()
    {
        var evidence = await Evaluator().EvaluateAsync(new ProductRelevanceQuery("run-1", 5, "safety helmets"), CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.False(evidence!.IsRelevant);
    }

    [Theory]
    [InlineData(1, "safety helmets")]
    [InlineData(4, "safety helmets")]
    [InlineData(5, "safety helmets")]
    [InlineData(5, "office notepads")]
    [InlineData(2, "helmets")]
    public async Task Verdict_is_exactly_what_the_existing_Phase_5_rules_give(int productId, string item)
    {
        var product = FakeCatalogueQueries.Products.Single(p => p.Id == productId);
        var expected = ProductRelevance.Evaluate(item, product.Name, product.Description, product.Category.Name);

        var evidence = await Evaluator().EvaluateAsync(new ProductRelevanceQuery("run-1", productId, item), CancellationToken.None);

        Assert.Equal(expected.IsRelevant, evidence!.IsRelevant);
        Assert.Equal(expected.Message, evidence.Message);
    }

    [Fact]
    public async Task Unknown_product_gives_no_evidence_so_governance_fails_closed()
    {
        var evidence = await Evaluator().EvaluateAsync(new ProductRelevanceQuery("run-1", 999, "safety helmets"), CancellationToken.None);
        Assert.Null(evidence);
    }

    [Fact]
    public async Task Evidence_flows_through_the_governance_relevance_policy_and_a_wrong_product_is_denied()
    {
        var policy = new ProductRelevancePolicy(new GovernancePolicyOptions());

        var good = await Candidate(productId: 1, item: "safety helmets", policy);
        Assert.Equal(PolicyOutcome.Allowed, good.Outcome);

        var bad = await Candidate(productId: 5, item: "safety helmets", policy);
        Assert.Equal(PolicyOutcome.Denied, bad.Outcome);
    }

    private static async Task<PolicyResult> Candidate(int productId, string item, ProductRelevancePolicy policy)
    {
        var evidence = await Evaluator().EvaluateAsync(new ProductRelevanceQuery("run-1", productId, item), CancellationToken.None);
        var proposal = new GovernanceProposal(
            "run-1", "conv-1", $"I need {item}", item, "construction", "Safety & PPE", "CC-100",
            productId, "SKU", "Product", 1, "Supplier", "each", 10, 5000, "NZD", 50000);
        var bundle = new GovernanceEvidenceBundle(
            EvidenceResult<SupplierEligibilityEvidence>.Unavailable("n/a"),
            EvidenceResult<ProductRelevanceEvidence>.Available(evidence!),
            EvidenceResult<BudgetAllocationEvidence>.Unavailable("n/a"),
            EvidenceResult<BudgetCommitmentEvidence>.Unavailable("n/a"),
            EvidenceResult<StockOnHandEvidence>.Unavailable("n/a"),
            EvidenceResult<StockReservationEvidence>.Unavailable("n/a"));
        var candidate = new GovernanceCandidate(ProposalHasher.Seal(proposal), proposal, bundle, Now);
        return policy.Evaluate(candidate);
    }

    [Fact]
    public void Governance_still_does_not_reference_the_api()
    {
        var names = typeof(ProductRelevancePolicy).Assembly.GetReferencedAssemblies().Select(a => a.Name);
        Assert.DoesNotContain("Procurement.Api", names);
    }
}
