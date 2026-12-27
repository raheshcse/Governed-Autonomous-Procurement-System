namespace Procurement.Governance.Models;

/// <summary>
/// The procurement proposal content that governance protects. It is a flat, immutable snapshot of the material fields of a
/// Phase 5 proposal offer plus the run correlation. Text and count fields are nullable because the proposal arrives from the
/// application (and, through it, from an AI-assisted run): a missing value must be representable so INV-04 can reject it.
///
/// Every field here is part of the canonical form and the SHA-256 hash (INV-03), so none can change without detection.
/// Deliberately NOT part of the proposal: the supplier status, stock level and validation checks that Phase 5 attached to its offer.
/// Those are snapshots, not proposal content; governance obtains the authoritative values itself through providers.
/// </summary>
/// <param name="RunId">The procurement run that produced the proposal (correlation).</param>
/// <param name="ConversationId">The conversation the run belongs to (correlation).</param>
/// <param name="OriginalRequest">The user's original request text (correlation and audit).</param>
/// <param name="ItemDescription">The validated item the user asked for (from the normalised request). Relevance is judged against this.</param>
/// <param name="IndustryCode">The industry the procurement belongs to.</param>
/// <param name="CategoryName">The proposed product's category.</param>
/// <param name="CostCentreCode">The department or cost centre whose budget pays. Supplied by the application, never by the AI model.</param>
/// <param name="ProductId">The catalogue product id.</param>
/// <param name="Sku">The product SKU.</param>
/// <param name="ProductName">The product name.</param>
/// <param name="SupplierId">The catalogue supplier id.</param>
/// <param name="SupplierName">The supplier name.</param>
/// <param name="UnitOfMeasure">The unit the price is for (for example "each").</param>
/// <param name="Quantity">The requested quantity.</param>
/// <param name="UnitPriceCents">The unit price in whole NZD cents.</param>
/// <param name="Currency">The currency code. Only NZD is supported.</param>
/// <param name="TotalCents">The total procurement amount in whole NZD cents (unit price times quantity).</param>
public sealed record GovernanceProposal(
    string? RunId,
    string? ConversationId,
    string? OriginalRequest,
    string? ItemDescription,
    string? IndustryCode,
    string? CategoryName,
    string? CostCentreCode,
    int ProductId,
    string? Sku,
    string? ProductName,
    int SupplierId,
    string? SupplierName,
    string? UnitOfMeasure,
    int? Quantity,
    long UnitPriceCents,
    string? Currency,
    long? TotalCents);

/// <summary>
/// A proposal together with the SHA-256 hash taken when governance evaluation began. The hash is the protection:
/// at the gate the proposal is hashed again and compared. Create one with <c>ProposalHasher.Seal</c>.
/// </summary>
/// <param name="Proposal">The proposal as it was when sealed.</param>
/// <param name="Hash">Lower-case hexadecimal SHA-256 of the canonical proposal (64 characters). Null or malformed means the seal is unusable.</param>
public sealed record SealedProposal(GovernanceProposal Proposal, string? Hash);
