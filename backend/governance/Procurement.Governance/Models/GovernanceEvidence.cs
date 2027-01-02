using Procurement.Core.Domain.Enums;

namespace Procurement.Governance.Models;

/// <summary>What the supplier provider reports about the proposed supplier and the product's supplier relationship.</summary>
/// <param name="Metadata">Source and observation time.</param>
/// <param name="SupplierId">The supplier these facts are about.</param>
/// <param name="ProductId">The product these facts are about.</param>
/// <param name="ProductSupplierId">The supplier that actually supplies <paramref name="ProductId"/> in the authoritative catalogue.</param>
/// <param name="ComplianceStatus">The supplier's authoritative compliance status. A value outside the enum is treated as invalid evidence.</param>
public sealed record SupplierEligibilityEvidence(
    EvidenceMetadata? Metadata,
    int SupplierId,
    int ProductId,
    int ProductSupplierId,
    SupplierComplianceStatus ComplianceStatus);

/// <summary>The question put to the product relevance evaluator: is this product what the original validated request asked for?</summary>
/// <param name="RunId">The run (correlation).</param>
/// <param name="ProductId">The proposed product.</param>
/// <param name="ItemDescription">The validated item description from the original request.</param>
public sealed record ProductRelevanceQuery(string? RunId, int ProductId, string? ItemDescription);

/// <summary>The answer of the relevance evaluator, with the correlation it was asked about so it can be checked.</summary>
/// <param name="Metadata">Source and observation time.</param>
/// <param name="RunId">Echo of the run the answer is for.</param>
/// <param name="ProductId">Echo of the product the answer is for.</param>
/// <param name="ItemDescription">Echo of the original request item the product was compared with.</param>
/// <param name="IsRelevant">True if the product satisfies the request.</param>
/// <param name="Message">The evaluator's explanation.</param>
public sealed record ProductRelevanceEvidence(
    EvidenceMetadata? Metadata,
    string? RunId,
    int ProductId,
    string? ItemDescription,
    bool IsRelevant,
    string? Message);

/// <summary>The organisational budget allocated to a cost centre for a budget period. NOT the budget a user typed into a request.</summary>
/// <param name="Metadata">Source and observation time.</param>
/// <param name="CostCentreCode">The department or cost centre the allocation belongs to.</param>
/// <param name="PeriodStart">First day of the budget period (inclusive).</param>
/// <param name="PeriodEnd">Last day of the budget period (inclusive).</param>
/// <param name="AllocatedCents">The allocation in whole NZD cents. Null means unknown.</param>
/// <param name="Currency">The currency code.</param>
public sealed record BudgetAllocationEvidence(
    EvidenceMetadata? Metadata,
    string? CostCentreCode,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    long? AllocatedCents,
    string? Currency);

/// <summary>The amount already committed against a cost centre's budget for the same period. Unknown commitments are NOT zero.</summary>
/// <param name="Metadata">Source and observation time.</param>
/// <param name="CostCentreCode">The cost centre.</param>
/// <param name="PeriodStart">First day of the budget period (inclusive).</param>
/// <param name="PeriodEnd">Last day of the budget period (inclusive).</param>
/// <param name="CommittedCents">Existing commitments in whole NZD cents. Null means unknown.</param>
/// <param name="Currency">The currency code.</param>
public sealed record BudgetCommitmentEvidence(
    EvidenceMetadata? Metadata,
    string? CostCentreCode,
    DateOnly PeriodStart,
    DateOnly PeriodEnd,
    long? CommittedCents,
    string? Currency);

/// <summary>The stock one specific supplier holds of one specific product. Stock of different suppliers is never combined.</summary>
/// <param name="Metadata">Source and observation time.</param>
/// <param name="SupplierId">The supplier.</param>
/// <param name="ProductId">The product.</param>
/// <param name="TracksStock">False for items without a stock level (services); their availability is unknown.</param>
/// <param name="OnHandQuantity">Supplier on-hand quantity. Null means unknown.</param>
/// <param name="UnitOfMeasure">The unit the quantity is counted in. PRE-02 only compares quantities counted in the same unit as the
/// proposal; a missing unit or a different unit is a finding (no conversion rule exists, so none is invented). Added in the Phase 6.4 review.</param>
public sealed record StockOnHandEvidence(
    EvidenceMetadata? Metadata,
    int SupplierId,
    int ProductId,
    bool TracksStock,
    long? OnHandQuantity,
    string? UnitOfMeasure = null);

/// <summary>The quantity already reserved for one supplier's stock of one product. Unknown reservations are NOT zero.</summary>
/// <param name="Metadata">Source and observation time.</param>
/// <param name="SupplierId">The supplier.</param>
/// <param name="ProductId">The product.</param>
/// <param name="ReservedQuantity">Reserved quantity. Null means unknown.</param>
/// <param name="UnitOfMeasure">The unit the reserved quantity is counted in (see <see cref="StockOnHandEvidence"/>).</param>
public sealed record StockReservationEvidence(
    EvidenceMetadata? Metadata,
    int SupplierId,
    int ProductId,
    long? ReservedQuantity,
    string? UnitOfMeasure = null);

/// <summary>
/// Whether this very proposal was already used for a purchase order. It is about the proposal's own identity (the id of the saved recommendation), never about its product,
/// supplier or requester: a new recommendation for the same product is a different proposal.
/// </summary>
/// <param name="Metadata">Source and observation time.</param>
/// <param name="ProposalId">Echo of the proposal the answer is about (<see cref="GovernanceProposal.RunId"/>).</param>
/// <param name="OtherOrderNumbers">The orders already made from it, whatever their status, without the order that is being evaluated. Null means unknown.</param>
public sealed record ProposalUseEvidence(
    EvidenceMetadata? Metadata,
    string? ProposalId,
    IReadOnlyList<string>? OtherOrderNumbers);

/// <summary>
/// Evidence that was either obtained or could not be obtained. "Could not be obtained" (no provider configured, the provider
/// returned nothing, or the provider failed) is a normal, explicit state, never a default value, so policies fail closed on it.
/// </summary>
/// <typeparam name="T">The evidence type.</typeparam>
public sealed class EvidenceResult<T> where T : class
{
    private EvidenceResult(T? value, string? unavailableReason)
    {
        Value = value;
        UnavailableReason = unavailableReason;
    }

    /// <summary>The evidence, or null when it is unavailable.</summary>
    public T? Value { get; }

    /// <summary>Why the evidence is unavailable. Contains no exception text, only the exception type name.</summary>
    public string? UnavailableReason { get; }

    /// <summary>True when evidence was obtained.</summary>
    public bool IsAvailable => Value is not null;

    /// <summary>Wraps obtained evidence.</summary>
    public static EvidenceResult<T> Available(T value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return new EvidenceResult<T>(value, null);
    }

    /// <summary>Marks evidence as not obtainable.</summary>
    public static EvidenceResult<T> Unavailable(string reason) => new(null, reason);
}

/// <summary>All the independently obtained evidence the policies need for one proposal.</summary>
public sealed record GovernanceEvidenceBundle(
    EvidenceResult<SupplierEligibilityEvidence> Supplier,
    EvidenceResult<ProductRelevanceEvidence> Relevance,
    EvidenceResult<BudgetAllocationEvidence> BudgetAllocation,
    EvidenceResult<BudgetCommitmentEvidence> BudgetCommitments,
    EvidenceResult<StockOnHandEvidence> StockOnHand,
    EvidenceResult<StockReservationEvidence> StockReservations)
{
    /// <summary>Whether the proposal was already used for an order. Unknown until the collector sets it, so INV-03 fails closed when nobody asked.</summary>
    public EvidenceResult<ProposalUseEvidence> ProposalUse { get; init; } = EvidenceResult<ProposalUseEvidence>.Unavailable("Proposal use: not collected.");

    /// <summary>A bundle in which nothing could be obtained. Every policy fails closed on it.</summary>
    public static GovernanceEvidenceBundle Unavailable(string reason) => new(
        EvidenceResult<SupplierEligibilityEvidence>.Unavailable(reason),
        EvidenceResult<ProductRelevanceEvidence>.Unavailable(reason),
        EvidenceResult<BudgetAllocationEvidence>.Unavailable(reason),
        EvidenceResult<BudgetCommitmentEvidence>.Unavailable(reason),
        EvidenceResult<StockOnHandEvidence>.Unavailable(reason),
        EvidenceResult<StockReservationEvidence>.Unavailable(reason));
}

/// <summary>
/// Everything one governance evaluation looks at. This is the object handed to the VSL gates as their "candidate input".
/// </summary>
/// <param name="Sealed">The proposal and the hash taken at the start of evaluation.</param>
/// <param name="Proposal">The proposal as it stands at the gate. INV-03 compares its hash with the seal.</param>
/// <param name="Evidence">The independently obtained evidence.</param>
/// <param name="EvaluatedAt">The evaluation time, taken once, so every policy judges freshness against the same instant.</param>
public sealed record GovernanceCandidate(
    SealedProposal Sealed,
    GovernanceProposal Proposal,
    GovernanceEvidenceBundle Evidence,
    DateTimeOffset EvaluatedAt);
