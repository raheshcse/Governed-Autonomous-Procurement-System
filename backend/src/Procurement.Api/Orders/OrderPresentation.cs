using Procurement.Api.Presentation;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;

namespace Procurement.Api.Orders;

/// <summary>Where an order is, for its requester: what happened, why, and what to do next.</summary>
public sealed record OrderProgressView(string Title, string Message, IReadOnlyList<OutcomeReason> Reasons, IReadOnlyList<string> NextSteps)
{
    /// <summary>Whether it once passed the required checks and went to an approver. A cancelled order does not say that by its status.</summary>
    public bool WasSentForApproval { get; init; }
}

/// <summary>
/// Orders in business words, for the people who buy and decide. The Auditor gets the recorded events and results themselves. Only known events are listed: a kind of event that is
/// added later is not shown to a requester or an approver until somebody decides that it should be.
/// </summary>
public static class OrderPresentation
{
    private const string AskAgain = "Ask the assistant for a new recommendation if you still need this.";

    /// <summary>The product was changed in the catalogue. That stops the order whatever the six conditions say: it is no longer what was checked and approved.</summary>
    internal const string CatalogueChanged = "CATALOGUE_CHANGED";

    private static readonly OutcomeReason Changed = new(BusinessWords.Areas.Product, "The price, the supplier or the product has changed.", "The order no longer matches the catalogue.");

    public static OrderProgressView Progress(Order order, IReadOnlyList<AuditEvent> events, IReadOnlyList<DecisionView> decisions) =>
        Words(order, events, decisions) with { WasSentForApproval = events.Any(e => e.EventType == OrderEventTypes.EnteredApprovalQueue) };

    private static OrderProgressView Words(Order order, IReadOnlyList<AuditEvent> events, IReadOnlyList<DecisionView> decisions)
    {
        var approver = decisions.LastOrDefault(d => !d.Superseded)?.ApproverName ?? "An approver";
        return order.Status switch
        {
            OrderStatus.Draft or OrderStatus.Submitted or OrderStatus.GovernancePending => new("The required checks are not finished.",
                "Your request was received, but it has not been sent to an approver yet.", [], ["Run the checks again in a moment."]),
            OrderStatus.GovernanceDenied => Stopped(order, events, decisions),
            OrderStatus.PendingApproval => new("Your request is waiting for approval.",
                "Your request is now with an authorised approver. Nothing will be ordered until it is approved.", [], []),
            OrderStatus.Approved => new("Your request was approved.", $"{approver} approved it. You can now start the simulated purchase.", [], []),
            OrderStatus.Rejected => new("Your request was rejected.", $"{approver} rejected it. The reason is shown below.", [], [AskAgain]),
            OrderStatus.ExecutionPending or OrderStatus.Executing => new("The simulated purchase has started.", "Your request was approved and is being completed.", [], []),
            OrderStatus.Executed => new("The simulated purchase is complete.", "No supplier was contacted and no money moved.", [], []),
            OrderStatus.ExecutionFailed => new("The simulated purchase could not be completed.", "Your approval still counts. Nothing was bought.", [], ["Try again."]),
            OrderStatus.Cancelled => new("You cancelled this request.", "Nothing will be ordered. The record of the request stays.", [], []),
            _ => new("This request is on hold.", "Contact procurement support.", [], []),
        };
    }

    private static OrderProgressView Stopped(Order order, IReadOnlyList<AuditEvent> events, IReadOnlyList<DecisionView> decisions)
    {
        const string title = "This request could not proceed.";
        var message = WasApproved(decisions)
            ? "It was approved, but the required checks were made again before the purchase and it no longer passed them. It is closed and nothing was ordered."
            : "It is closed and nothing was ordered.";
        if (ByCatalogue(events))
        {
            return new(title, message, [Changed], [AskAgain]);
        }

        var (reasons, steps, _) = BusinessWords.Failures(Conditions(events.Select(OrderQueries.Parse).LastOrDefault(g => g is not null)), Purchase(order));
        return new(title, message, reasons, [.. steps, AskAgain]);
    }

    private static bool WasApproved(IReadOnlyList<DecisionView> decisions) => decisions.Any(d => d.Decision == nameof(ApprovalDecision.Approved));

    private static bool ByCatalogue(IReadOnlyList<AuditEvent> events) => events.LastOrDefault(e => e.EventType == OrderEventTypes.GovernanceDenied)?.ReasonCode == CatalogueChanged;

    /// <summary>When and why governance stopped the order, and whether a person had approved it by then. Null for an order that governance did not stop.</summary>
    /// <param name="inWords">In business words for an approver; otherwise the recorded text, for the Auditor.</param>
    public static OrderDenialView? Denial(Order order, IReadOnlyList<AuditEvent> events, IReadOnlyList<DecisionView> decisions, bool inWords) =>
        order.Status == OrderStatus.GovernanceDenied && events.LastOrDefault(e => e.EventType == OrderEventTypes.GovernanceDenied) is { } denied
            ? new OrderDenialView(OrderQueries.Utc(denied.OccurredAtUtc), WasApproved(decisions),
                inWords ? WhyStopped(order, denied, events.Select(OrderQueries.Parse).LastOrDefault(g => g is not null)) : denied.Summary)
            : null;

    /// <summary>What an approver reads of the last check: whether it cleared the order, and each required check in words.</summary>
    public static (GovernanceResultView? Governance, IReadOnlyList<BusinessCheck> Checks) ForApprover(Order order, GovernanceResultView? recorded, IReadOnlyList<AuditEvent> events)
    {
        if (recorded is null)
        {
            return (null, []);
        }

        var shown = recorded with { DecisionId = null, Conditions = [] };
        var checks = BusinessWords.Checks(Conditions(recorded), Purchase(order));
        return order.Status == OrderStatus.GovernanceDenied && ByCatalogue(events)
            ? (shown with { Cleared = false, Outcome = "Denied" }, [new BusinessCheck("Catalogue", false, $"{Changed.Title} {Changed.Message}"), .. checks])
            : (shown, checks);
    }

    /// <summary>A decision without the ids and authority limits behind it.</summary>
    public static DecisionView ForRequester(DecisionView d) => d with { ApproverUserId = string.Empty, ApproverRole = null, AuthorityLimitCents = null, AuthorityDepartment = null, AuthorityCostCentre = null };

    public static IReadOnlyList<OrderHistoryEntry> History(Order order, IReadOnlyList<AuditEvent> events, IReadOnlyDictionary<string, string> names)
    {
        var story = new List<OrderHistoryEntry>();
        GovernanceResultView? checkedAs = null;
        foreach (var e in events)
        {
            checkedAs = OrderQueries.Parse(e) ?? checkedAs;
            (string Title, string Outcome, string Text)? entry = e.EventType switch
            {
                OrderEventTypes.Submitted => ("Submitted", string.Empty, "The request was submitted."),
                OrderEventTypes.GovernanceCompleted or OrderEventTypes.RevalidationCompleted when e.Outcome == "Unavailable" => ("Checks not finished", string.Empty, "The required checks could not be completed."),
                OrderEventTypes.GovernanceCompleted when e.Outcome == "Allowed" && checkedAs?.Stage == "submission" => ("Checks completed", string.Empty, "The request passed the required checks. This is not an approval."),
                OrderEventTypes.GovernanceDenied => ("Could not proceed", "Failed", WhyStopped(order, e, checkedAs)),
                OrderEventTypes.EnteredApprovalQueue => ("Sent for approval", string.Empty, "The request waits for an authorised approver."),
                OrderEventTypes.ReviewStarted => ("Opened by an approver", string.Empty, string.Empty),
                OrderEventTypes.Approved => ("Approved", "Approved", e.Summary),
                OrderEventTypes.Rejected => ("Rejected", "Rejected", e.Summary),
                OrderEventTypes.ExecutionStarted => ("Simulated purchase started", string.Empty, string.Empty),
                OrderEventTypes.ExecutionCompleted => ("Simulated purchase completed", "Executed", "No supplier was contacted and no money moved."),
                OrderEventTypes.ExecutionFailed => ("Simulated purchase failed", "Failed", "It can be tried again."),
                OrderEventTypes.Cancelled => ("Cancelled", string.Empty, e.Summary),
                OrderEventTypes.DuplicateBlocked => ("Submitted again", string.Empty, "The same recommendation was submitted again. No second order was made."),
                _ => null,
            };
            if (entry is { } shown)
            {
                story.Add(new OrderHistoryEntry(OrderQueries.Utc(e.OccurredAtUtc), shown.Title, string.Empty, e.ActorType == ActorType.Human ? OrderQueries.Name(names, e.ActorId) : "system",
                    e.ActorRole, shown.Outcome, null, shown.Text));
            }
        }

        return story;
    }

    private static string WhyStopped(Order order, AuditEvent e, GovernanceResultView? checkedAs)
    {
        IReadOnlyList<OutcomeReason> reasons = e.ReasonCode == CatalogueChanged ? [Changed] : BusinessWords.Failures(Conditions(checkedAs), Purchase(order)).Reasons;
        return reasons.Count == 0 ? "The request did not pass a required check." : string.Join(" ", reasons.Select(r => $"{r.Title} {r.Message}".Trim()));
    }

    /// <summary>
    /// A refusal in words for the person who gets it. What exactly failed inside (a hash, a signature, the ledger, a governance rule) is recorded for the Auditor and written to the
    /// log; for a requester it is not a thing to act on, and it says something about the controls.
    /// </summary>
    public static (string Code, string Message) Refusal(string code, string message, bool requester) => code switch
    {
        "GOVERNANCE_DENIED" when requester => ("CANNOT_PROCEED", "The request no longer passes the required checks, so nothing was done. Open it to see why."),
        "GOVERNANCE_DENIED" => (code, "The order no longer passes the required checks, so it was not approved. The reasons are shown with the order."),
        CatalogueChanged when requester => (code, "The price, the supplier or the product has changed, so nothing was done. Ask the assistant for a new recommendation."),
        "GOVERNANCE_UNAVAILABLE" when requester => ("CHECKS_UNAVAILABLE", "The required checks could not be completed right now, so nothing was done. Please try again shortly."),
        "NOT_AWAITING_GOVERNANCE" when requester => ("CHECKS_FINISHED", "The checks of this request are already finished."),
        "RECOMMENDATION_STALE" => (code, "This recommendation needs to be refreshed: the product, its price or its supplier has changed. Nothing was submitted."),
        "INVALID_TRANSITION" when requester => ("CANNOT_COMPLETE", "This cannot be done with the request as it is now. Nothing was changed."),
        "RECOMMENDATION_INTEGRITY_FAILED" or "ORDER_INTEGRITY_FAILED" or "EVIDENCE_MISMATCH" or "EVIDENCE_UNAVAILABLE" or "APPROVAL_INVALID" or "COMMITMENT_MISSING" or "SIGNING_UNAVAILABLE" when requester =>
            ("CANNOT_COMPLETE", "This cannot be completed right now. Nothing was changed. Please contact procurement support."),
        _ => (code, message),
    };

    private static IReadOnlyList<RecordedCondition> Conditions(GovernanceResultView? recorded) =>
        recorded?.Conditions.Select(c => new RecordedCondition(c.Code, c.Passed, c.Outcome, c.Findings)).ToList() ?? [];

    private static PurchaseFacts Purchase(Order order) =>
        new(OrderQueries.Context(order).ProductName, order.SupplierName, order.Lines.Single().Quantity, order.TotalCents, order.Currency, order.CostCentreCode);
}
