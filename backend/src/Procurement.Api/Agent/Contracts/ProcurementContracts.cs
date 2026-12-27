using System.ComponentModel.DataAnnotations;
using Procurement.Core.Domain.Enums;

namespace Procurement.Api.Agent;

// The public shapes of the procurement run API. They are plain DTOs: no EF Core entities, no database ids beyond
// the catalogue ids the user can already see. Money is always integer cents.

/// <summary>How a procurement run ended. None of these means an order exists.</summary>
public enum RunStatus
{
    /// <summary>Essential information is missing; the user is asked a question and nothing was searched.</summary>
    ClarificationNeeded,

    /// <summary>A recommendation passed the deterministic validation. It is NOT an order.</summary>
    ProposalReady,

    /// <summary>The catalogue has nothing that passes validation (or the industry has no catalogue data yet).</summary>
    NoEligibleCandidates,

    /// <summary>The run could not finish (provider or model problem). Surfaced to the API as an error response.</summary>
    Failed,
}

public enum ValidationStatus
{
    Passed,
    Failed,

    /// <summary>The catalogue has no data to decide this check. It is never treated as a pass.</summary>
    Unknown,
    NotApplicable,
}

/// <summary>The only step kinds a plan may contain in Phase 5. There is deliberately no "place order".</summary>
public enum PlanStepKind
{
    SearchCatalogue,
    EvaluateCandidates,
    ValidateProposal,
    BuildProposal,
}

public sealed class ProcurementRunRequest
{
    [Required, StringLength(2000, MinimumLength = 1)]
    public string Message { get; init; } = string.Empty;

    [Required, StringLength(64, MinimumLength = 1)]
    public string IndustryCode { get; init; } = string.Empty;

    /// <summary>Optional. Lets a follow-up message (an answer to a clarification question) continue the same request.</summary>
    [StringLength(64)]
    public string? ConversationId { get; init; }

    /// <summary>
    /// Optional. The cost centre the purchase would be charged to. Governance (PRE-01) needs it to check budget headroom. It is NEVER guessed:
    /// when it is missing the budget evidence is unavailable and governance does not clear the recommendation.
    /// </summary>
    [StringLength(64)]
    public string? CostCentreCode { get; init; }
}

/// <summary>The request after it was turned into structured fields. Null means "the user did not say".</summary>
public sealed record NormalizedRequest(
    string? ItemDescription,
    string? CategoryHint,
    int? Quantity,
    long? BudgetCents,
    string? Currency,
    string? DeliveryLocation,
    string? Deadline,
    IReadOnlyList<string> Specifications,
    IReadOnlyList<string> AdditionalConstraints)
{
    public static NormalizedRequest Empty { get; } = new(null, null, null, null, null, null, null, Array.Empty<string>(), Array.Empty<string>());
}

public sealed record MissingInformation(string Field, string Question);

public sealed record PlanStep(PlanStepKind Kind, string Description);

public sealed record ProcurementPlan(IReadOnlyList<PlanStep> Steps);

public sealed record ValidationCheck(string Code, ValidationStatus Status, string Message);

/// <summary>One product/supplier option with the backend-calculated cost and the validation checks it went through.</summary>
public sealed record ProposalOffer(
    int ProductId,
    string Sku,
    string ProductName,
    string CategoryName,
    int SupplierId,
    string SupplierName,
    SupplierComplianceStatus SupplierStatus,
    string UnitOfMeasure,
    long UnitPriceCents,
    string Currency,
    bool TracksStock,
    int? StockQuantity,
    int? RequestedQuantity,
    long? SubtotalCents,
    long? TotalCents,
    bool PassedValidation,
    IReadOnlyList<ValidationCheck> Checks);

public sealed record ProcurementProposal(
    ProposalOffer Recommended,
    IReadOnlyList<ProposalOffer> Alternatives,
    string Explanation,
    IReadOnlyList<string> Unknowns);

/// <summary>What the API returns for a run. <see cref="PurchaseOrderCreated"/> is always false in Phase 5.</summary>
public sealed record ProcurementRunResponse(
    string RunId,
    string ConversationId,
    RunStatus Status,
    string Message,
    string OriginalRequest,
    string IndustryCode,
    string IndustryName,
    NormalizedRequest? NormalizedRequest,
    IReadOnlyList<MissingInformation> MissingInformation,
    ProcurementPlan? Plan,
    ProcurementProposal? Proposal,
    IReadOnlyList<ProposalOffer> RejectedCandidates,
    IReadOnlyList<string> Assumptions,
    IReadOnlyList<string> Warnings,
    bool PurchaseOrderCreated,
    string Notice,
    ProposalGovernanceSummary? Governance = null);

public static class RunNotices
{
    public const string NoOrder = "No purchase order has been created or submitted. This is a recommendation only.";
}
