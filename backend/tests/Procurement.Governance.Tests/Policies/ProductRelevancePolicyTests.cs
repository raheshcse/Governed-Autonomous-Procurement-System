using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Policies;

public class ProductRelevancePolicyTests
{
    private static ProductRelevancePolicy Policy() => new(Options());

    private static GovernanceCandidate With(EvidenceResult<ProductRelevanceEvidence> relevance, GovernanceProposal? proposal = null)
    {
        var p = proposal ?? Proposal();
        return Candidate(p, Bundle(p) with { Relevance = relevance });
    }

    [Fact]
    public void Relevant_product_is_allowed()
    {
        Assert.Equal(PolicyOutcome.Allowed, Policy().Evaluate(Candidate()).Outcome);
    }

    [Fact]
    public void Irrelevant_product_is_denied_without_a_terminal_state()
    {
        var p = Proposal();
        var result = Policy().Evaluate(With(Avail(Relevance(p, relevant: false))));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("relevance.not_relevant"));
        Assert.Null(result.TerminalState);
    }

    [Fact]
    public void Missing_evidence_fails_closed()
    {
        var result = Policy().Evaluate(With(Missing<ProductRelevanceEvidence>()));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("relevance.evidence_unavailable"));
    }

    [Fact]
    public void Evidence_for_another_run_is_rejected()
    {
        var p = Proposal();
        var wrong = Relevance(p) with { RunId = "run-other" };
        var result = Policy().Evaluate(With(Avail(wrong)));
        Assert.False(result.IsAllowed);
        Assert.True(result.HasFinding("relevance.run_mismatch"));
    }

    [Fact]
    public void Evidence_for_another_product_is_rejected()
    {
        var p = Proposal();
        var wrong = Relevance(p) with { ProductId = 2 };
        var result = Policy().Evaluate(With(Avail(wrong)));
        Assert.False(result.IsAllowed);
        Assert.True(result.HasFinding("relevance.product_mismatch"));
    }

    [Fact]
    public void Evidence_produced_for_a_different_request_item_is_rejected()
    {
        var p = Proposal();
        var wrong = Relevance(p) with { ItemDescription = "office chairs" };
        var result = Policy().Evaluate(With(Avail(wrong)));
        Assert.False(result.IsAllowed);
        Assert.True(result.HasFinding("relevance.request_mismatch"));
    }

    [Fact]
    public void Missing_original_request_item_fails_closed()
    {
        var p = Proposal() with { ItemDescription = null };
        var result = Policy().Evaluate(With(Avail(Relevance(p)), p));
        Assert.False(result.IsAllowed);
        Assert.True(result.HasFinding("relevance.request_item_missing"));
    }

    [Fact]
    public void Stale_evidence_fails_closed()
    {
        var p = Proposal();
        var stale = Relevance(p, age: Options().RelevanceEvidenceMaxAge + TimeSpan.FromMinutes(1));
        var result = Policy().Evaluate(With(Avail(stale)));
        Assert.False(result.IsAllowed);
        Assert.True(result.HasFinding("relevance.stale"));
    }

    [Fact]
    public void Result_records_the_request_and_product_correlation()
    {
        var result = Policy().Evaluate(Candidate());
        Assert.Equal("safety helmets", result.Evidence["originalRequestItem"]);
        Assert.Equal("1", result.Evidence["productId"]);
        Assert.Equal("run-1", result.Evidence["runId"]);
    }
}
