using Procurement.Api.Presentation;

namespace Procurement.Api.Orders;

/// <summary>A submission names a saved recommendation. Product, price, quantity and requester are never taken from the client.</summary>
public sealed record SubmitOrderRequest(string? RecommendationId, string? CostCentreCode, string? Purpose);

/// <summary>The order of a submission, and whether it existed before.</summary>
public sealed record OrderSubmission(int OrderId, bool AlreadySubmitted);

/// <summary>Every action names the version and snapshot hash that the person was looking at. If the order is different by now, nothing happens.</summary>
public sealed record OrderActionRequest(int Version, string? SnapshotHash, string? Reason);

public sealed record GovernanceResultView(
    string? DecisionId, string Outcome, bool Cleared, IReadOnlyList<GovernanceConditionView> Conditions, DateTime EvaluatedAtUtc, string Stage);

public sealed record GovernanceConditionView(string Code, bool Passed, string Outcome, IReadOnlyList<string> Findings, double? Gamma = null, double? RequiredGamma = null);

public sealed record DecisionView(
    string Decision, string ApproverUserId, string ApproverName, string? ApproverRole, string? Reason, DateTime DecidedAtUtc, long? AuthorityLimitCents,
    string? AuthorityDepartment, string? AuthorityCostCentre, bool Superseded);

public sealed record BudgetView(long AllocatedCents, long CommittedCents, long RemainingCents, string Currency, DateOnly PeriodEnd);

/// <summary>One row of the list. <see cref="Actions"/> is what the server would let this person try now; it checks everything again when they do.</summary>
public sealed record OrderSummaryView(
    int Id, string OrderNumber, string Status, int Version, string SnapshotHash, string RequesterUserId, string RequesterName, string SupplierName, string CategoryName,
    string ProductName, int Quantity, long UnitPriceCents, long TotalCents, string Currency, string Department, string CostCentreCode, DateTime? SubmittedAtUtc,
    DateTime UpdatedAtUtc, string? GovernanceOutcome, IReadOnlyList<string> Actions);

public sealed record OrderDetailView(
    OrderSummaryView Summary, string Purpose, string ItemDescription, string Sku, string UnitOfMeasure, string? Deadline, string OriginalRequest,
    GovernanceResultView? Governance, IReadOnlyList<DecisionView> Decisions, BudgetView? Budget, string? SimulationReference, string? RejectionReason,
    IReadOnlyList<OrderHistoryEntry> History, string Notice)
{
    /// <summary>True only in the answer to a submission of a recommendation that already had this order. Nothing was created and nothing changed.</summary>
    public bool AlreadySubmitted { get; init; }

    /// <summary>For the requester only: where the request is, in words.</summary>
    public OrderProgressView? Progress { get; init; }

    /// <summary>For the approver and the Auditor, when governance stopped the order: when and why.</summary>
    public OrderDenialView? Denial { get; init; }

    /// <summary>For the approver only: the required checks in words. The Auditor gets the conditions themselves in <see cref="Governance"/>.</summary>
    public IReadOnlyList<BusinessCheck>? Checks { get; init; }
}

/// <summary><see cref="AfterApproval"/> says that a person had approved the order before. That approval stays on record and no longer counts.</summary>
public sealed record OrderDenialView(DateTime OccurredAtUtc, bool AfterApproval, string Message);

public sealed record OrderHistoryEntry(DateTime OccurredAtUtc, string EventType, string Category, string Actor, string? ActorRole, string Outcome, string? ReasonCode, string Summary);

public sealed record OrderListView(IReadOnlyList<OrderSummaryView> Orders, int? NextBefore);

public sealed record RecommendationView(
    string Id, DateTime CreatedAtUtc, string ProductName, string SupplierName, int Quantity, long UnitPriceCents, long TotalCents, string Currency, string? CostCentreCode,
    string OriginalRequest, ProcurementOutcome Outcome, int? OrderId, string? OrderNumber);
