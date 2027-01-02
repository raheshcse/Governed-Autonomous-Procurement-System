using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;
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

    /// <summary>The message was a question or conversation. It was answered from the saved conversation; nothing was searched, recommended or changed.</summary>
    Answered,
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

    /// <summary>A client-generated id for this submitted message, reused if the request is retried.</summary>
    [StringLength(64, MinimumLength = 16)]
    public string? ClientMessageId { get; init; }

    /// <summary>
    /// Optional. The cost centre the purchase would be charged to. Governance (PRE-01) needs it to check budget headroom. When it is left out, the server uses the
    /// person's cost centre if there is exactly one. With several it is NEVER guessed: the budget evidence is then unavailable and governance does not clear the recommendation.
    /// </summary>
    [StringLength(64)]
    public string? CostCentreCode { get; init; }

    /// <summary>The saved conversation, added by the server. It is never read from the request body.</summary>
    [JsonIgnore]
    public ConversationContext Context { get; init; } = ConversationContext.Empty;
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

/// <summary>The order that a requester made from a recommendation. The agent never makes one; the conversation history adds it when a saved recommendation is read again.</summary>
public sealed record SubmittedOrderReference(int Id, string OrderNumber, string Status, DateTime? SubmittedAtUtc);

/// <summary>A run as the server records it, with the full governance result. The requester gets <see cref="Presentation.RequesterRunView"/> of it. A run itself never creates an order: <see cref="PurchaseOrderCreated"/> is false and <see cref="SubmittedOrder"/> is null in its answer.</summary>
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
    ProposalGovernanceSummary? Governance = null,
    string? RecommendationId = null,
    OrganisationalBudgetCheck? OrganisationalBudget = null,
    SubmittedOrderReference? SubmittedOrder = null)
{
    /// <summary>What governance was asked about in this run, also when nothing could be recommended. For the evidence only: it is neither saved with the answer nor sent to anybody.</summary>
    [JsonIgnore]
    public IReadOnlyList<GovernedCandidate> GovernedCandidates { get; init; } = [];
}

/// <summary>One product of a run together with what governance said about it.</summary>
public sealed record GovernedCandidate(ProposalOffer Offer, ProposalGovernanceSummary Governance);

public static class RunNotices
{
    public const string NoOrder = "No purchase order has been created or submitted. This is a recommendation only.";

    /// <summary>The end of the message of a recommendation. It is left out when the saved message is read after the recommendation was submitted.</summary>
    public const string RecommendationOnly = " This is a recommendation only. Nothing is ordered until you submit it.";

    /// <summary>The end that messages saved before this wording have. It stopped being true when the recommendation was submitted.</summary>
    public const string EarlierRecommendationOnly = " This is a recommendation only; no order has been created.";

    /// <summary>A warning in the record. A requester gets the reasons instead.</summary>
    public const string NotCleared = "Governance did not clear this recommendation. See the governance result before acting on it.";

    public const string AnswerOnly = "This is an explanation only. Nothing was recommended, approved, ordered or changed.";
}
