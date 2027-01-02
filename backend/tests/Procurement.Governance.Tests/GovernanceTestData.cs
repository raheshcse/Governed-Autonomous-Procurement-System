using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;

namespace Procurement.Governance.Tests;

/// <summary>Builders for fictional, valid governance data. Every test starts from a fully valid candidate and changes one thing.</summary>
internal static class GovernanceTestData
{
    public static readonly DateTimeOffset Now = new(2026, 6, 15, 2, 0, 0, TimeSpan.Zero);

    public static readonly DateOnly PeriodStart = new(2026, 4, 1);

    public static readonly DateOnly PeriodEnd = new(2027, 3, 31);

    public static GovernancePolicyOptions Options() => new();

    public sealed class FixedClock : IGovernanceClock
    {
        public FixedClock(DateTimeOffset now) => UtcNow = now;

        public DateTimeOffset UtcNow { get; }
    }

    public static EvidenceMetadata Meta(TimeSpan? age = null, string? source = "test-provider") =>
        new(source, Now - (age ?? TimeSpan.FromMinutes(1)));

    public static GovernanceProposal Proposal() => new(
        RunId: "run-1",
        ConversationId: "conv-1",
        OriginalRequest: "I need 10 safety helmets",
        ItemDescription: "safety helmets",
        IndustryCode: "construction",
        CategoryName: "Safety & PPE",
        CostCentreCode: "CC-100",
        ProductId: 1,
        Sku: "HELM-01",
        ProductName: "Safety Helmet Yellow",
        SupplierId: 1,
        SupplierName: "Alpha Safety Supplies",
        UnitOfMeasure: "each",
        Quantity: 10,
        UnitPriceCents: 5000,
        Currency: "NZD",
        TotalCents: 50000);

    public static SupplierEligibilityEvidence Supplier(GovernanceProposal p, SupplierComplianceStatus status = SupplierComplianceStatus.Approved, TimeSpan? age = null) =>
        new(Meta(age), p.SupplierId, p.ProductId, p.SupplierId, status);

    public static ProductRelevanceEvidence Relevance(GovernanceProposal p, bool relevant = true, TimeSpan? age = null) =>
        new(Meta(age, "catalogue+ProductRelevance"), p.RunId, p.ProductId, p.ItemDescription, relevant, relevant ? "relevant" : "not relevant");

    public static BudgetAllocationEvidence Allocation(GovernanceProposal p, long allocated = 1_000_000, TimeSpan? age = null) =>
        new(Meta(age), p.CostCentreCode, PeriodStart, PeriodEnd, allocated, "NZD");

    public static BudgetCommitmentEvidence Commitments(GovernanceProposal p, long committed = 400_000, TimeSpan? age = null) =>
        new(Meta(age), p.CostCentreCode, PeriodStart, PeriodEnd, committed, "NZD");

    public static StockOnHandEvidence OnHand(GovernanceProposal p, long onHand = 100, TimeSpan? age = null) =>
        new(Meta(age), p.SupplierId, p.ProductId, true, onHand, p.UnitOfMeasure);

    public static StockReservationEvidence Reservations(GovernanceProposal p, long reserved = 20, TimeSpan? age = null) =>
        new(Meta(age), p.SupplierId, p.ProductId, reserved, p.UnitOfMeasure);

    public static GovernanceEvidenceBundle Bundle(GovernanceProposal p) => new(
        EvidenceResult<SupplierEligibilityEvidence>.Available(Supplier(p)),
        EvidenceResult<ProductRelevanceEvidence>.Available(Relevance(p)),
        EvidenceResult<BudgetAllocationEvidence>.Available(Allocation(p)),
        EvidenceResult<BudgetCommitmentEvidence>.Available(Commitments(p)),
        EvidenceResult<StockOnHandEvidence>.Available(OnHand(p)),
        EvidenceResult<StockReservationEvidence>.Available(Reservations(p)))
    {
        ProposalUse = EvidenceResult<ProposalUseEvidence>.Available(Use(p)),
    };

    /// <summary>The orders already made from the proposal: none, unless a test names some.</summary>
    public static ProposalUseEvidence Use(GovernanceProposal p, params string[] otherOrders) => new(Meta(), p.RunId, otherOrders);

    /// <summary>A provider that knows of no order for any proposal.</summary>
    public sealed class NoOrders : IProposalUseEvidenceProvider
    {
        public Task<ProposalUseEvidence?> GetUseAsync(string proposalId, CancellationToken cancellationToken) =>
            Task.FromResult<ProposalUseEvidence?>(new(Meta(), proposalId, []));
    }

    /// <summary>A candidate sealed from the proposal. Evidence defaults to fully valid.</summary>
    public static GovernanceCandidate Candidate(GovernanceProposal? proposal = null, GovernanceEvidenceBundle? bundle = null, DateTimeOffset? now = null)
    {
        var p = proposal ?? Proposal();
        return new GovernanceCandidate(ProposalHasher.Seal(p), p, bundle ?? Bundle(p), now ?? Now);
    }

    public static EvidenceResult<T> Avail<T>(T value) where T : class => EvidenceResult<T>.Available(value);

    public static EvidenceResult<T> Missing<T>() where T : class => EvidenceResult<T>.Unavailable("test: not provided");

    public static GovernanceCandidate WithBudget(long allocated, long committed, long totalCents)
    {
        var p = Proposal() with { Quantity = 1, UnitPriceCents = totalCents, TotalCents = totalCents };
        var bundle = Bundle(p) with
        {
            BudgetAllocation = Avail(Allocation(p, allocated)),
            BudgetCommitments = Avail(Commitments(p, committed)),
        };
        return Candidate(p, bundle);
    }

    public static GovernanceCandidate WithStock(long onHand, long reserved, int quantity)
    {
        var p = Proposal() with { Quantity = quantity, TotalCents = 5000L * quantity };
        var bundle = Bundle(p) with
        {
            StockOnHand = Avail(OnHand(p, onHand)),
            StockReservations = Avail(Reservations(p, reserved)),
        };
        return Candidate(p, bundle);
    }
}
