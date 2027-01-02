using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Procurement.Api.Agent;
using Procurement.Api.GovernanceAudit;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Audit;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Orders;

/// <summary>What an event of a request is about. It names no person and quotes nothing that somebody wrote.</summary>
public sealed record RequestSubjectView(
    string RequestId, string? Department, string? CostCentreCode, int? ProductId = null, string? Sku = null, string? ProductName = null, int? SupplierId = null,
    string? SupplierName = null, string? SupplierStatus = null, int? Quantity = null, long? TotalCents = null, string? Currency = null);

/// <summary>
/// Records what governance decided about a request for a recommendation, whether or not an order ever comes of it. It uses the same journal and the same ledger as orders:
/// the requester asked, governance began, governance finished (once per product it was asked about), and the recommendation was cleared or blocked.
///
/// It decides nothing. When the evidence cannot be written, the governance result stays what it is, but the recommendation is not saved, so that nothing can be submitted that
/// has no evidence. A refusal stays a refusal. Both cases are logged and recorded as a security event.
/// </summary>
public sealed class RecommendationEvidence(ProcurementDbContext db, OrderJournal journal, RecommendationStore recommendations, ILogger<RecommendationEvidence> logger) : IRecommendationEvidence
{
    public const string Stage = "recommendation";
    public const string Interrupted = "EVALUATION_INTERRUPTED";
    public const string GovernanceUnavailable = "GOVERNANCE_UNAVAILABLE";

    private static readonly OrderActor System = new("system:recommendation-workflow", ActorType.System, null);

    /// <summary>The backend's own checks: the reason to record, and the governance rule that checks the same thing. When that rule failed too, it is the reason.</summary>
    private static readonly Dictionary<string, (string Reason, string? Rule)> Checks = new(StringComparer.Ordinal)
    {
        ["supplier_eligible"] = ("SUPPLIER_NOT_ELIGIBLE", "INV-01"),
        ["stock"] = ("STOCK_NOT_ENOUGH", "PRE-02"),
        ["product_active"] = ("PRODUCT_INACTIVE", null),
        ["quantity_valid"] = ("QUANTITY_NOT_VALID", null),
        ["budget"] = ("SPENDING_LIMIT_EXCEEDED", null), // the limit that the person gave, not the budget of the cost centre
    };

    private OrderActor? _requester;
    private string? _department;
    private string? _costCentre;
    private RequestReference? _request;
    private List<RequestEvent> _notYetRecorded = [];

    /// <summary>Who asks, and for which cost centre. The department is null unless the cost centre belongs to exactly one.</summary>
    public void For(OrderActor requester, string? department, string? costCentreCode) => (_requester, _department, _costCentre) = (requester, department, Plain(costCentreCode));

    public async Task GovernanceStartsAsync(string runId, IReadOnlyList<ProposalOffer> candidates)
    {
        if (_requester is null)
        {
            return;
        }

        _request = new RequestReference(runId, _department, _costCentre);
        var only = candidates.Count == 1 ? candidates[0] : null;
        _notYetRecorded =
        [
            Event(OrderEventTypes.RecommendationRequested, OrderEventCategories.HumanAction, _requester, "Recorded", "Asked the assistant for a recommendation.", null),
            Event(OrderEventTypes.GovernanceStarted, OrderEventCategories.SystemOperation, System, "Recorded",
                only is null ? $"Governance check of {candidates.Count} products started." : $"Governance check of {Name(only)} started.", only),
        ];

        // Before the check, so that one that never finishes is visible. If this fails, the events are written with the result.
        _notYetRecorded = await TryCommitAsync(_notYetRecorded, null) is not null ? [] : _notYetRecorded.Select(Again).ToList();
    }

    /// <summary>
    /// Records the result and, for a ready proposal, saves the recommendation in the same transaction. Returns its id, or null when there is nothing to submit
    /// or when the evidence could not be written.
    /// </summary>
    public async Task<string?> FinishAsync(ProcurementRunResponse run, string? costCentreCode)
    {
        if (_request is null || _requester is null || run.GovernedCandidates.Count == 0)
        {
            return null;
        }

        var events = new List<RequestEvent>(_notYetRecorded);
        events.AddRange(run.GovernedCandidates.Select(Completed));
        events.Add(run.Proposal is { } proposal ? Ready(run, proposal.Recommended, run.GovernedCandidates[0].Governance) : Blocked(run));
        var id = await TryCommitAsync(events, () => recommendations.Add(_requester.Id, run, costCentreCode));
        _request = null;
        return id is { Length: > 0 } ? id : null;
    }

    /// <summary>Governance began, but there is no result and there will be none.</summary>
    public async Task InterruptedAsync()
    {
        if (_request is null)
        {
            return;
        }

        await TryCommitAsync(
            [.. _notYetRecorded, Event(OrderEventTypes.GovernanceCompleted, OrderEventCategories.GovernanceDecision, System, "Unavailable",
                "The governance check stopped before it had a result. Nothing was recommended.", null, Interrupted)], null);
        _request = null;
    }

    /// <summary>A submission that was refused before there was an order. The refusal does not depend on this record.</summary>
    public async Task SubmissionRefusedAsync(OrderActor requester, Recommendation recommendation, GovernanceProposal? proposal, string? department, OrderRefusedException refusal, bool securityIncident)
    {
        // With a changed proposal nothing in it is repeated as a fact.
        _request = new RequestReference(recommendation.Id, department, Plain(proposal?.CostCentreCode));
        var subject = new RequestSubjectView(_request.Key, department, _request.CostCentreCode, proposal?.ProductId, proposal?.Sku, proposal?.ProductName, proposal?.SupplierId, proposal?.SupplierName,
            null, proposal?.Quantity, proposal?.TotalCents, proposal?.Currency);
        await TryCommitAsync(
            [new RequestEvent(
                journal.NewRequestEvent(OrderEventTypes.SubmissionRefused, securityIncident ? OrderEventCategories.SecurityIncident : OrderEventCategories.SystemOperation, requester, "Refused",
                    "The submission was refused and no order was made. " + refusal.Message, Details(null, subject), refusal.Code, proposalHash: recommendation.ProposalHash),
                proposal?.ProductId, proposal?.SupplierId)], null);
        _request = null;
    }

    // ------------------------------------------------------------------ the events

    private RequestEvent Completed(GovernedCandidate candidate)
    {
        var g = candidate.Governance;
        var failed = Failed(g);
        var view = new GovernanceResultView(g.Audit?.GovernanceDecisionId, g.Decision, g.Cleared,
            g.Conditions.Select(c => new GovernanceConditionView(c.Code, c.Passed, c.Outcome, c.Findings, c.Gamma, c.RequiredGamma)).ToList(), journal.Now, Stage);
        var text = !g.Evaluated ? $"Governance could not check {Name(candidate.Offer)}."
            : g.Cleared ? $"Governance has no objection to {Name(candidate.Offer)}. This is not an approval."
            : $"Governance does not clear {Name(candidate.Offer)}: " + string.Join(" ", g.Conditions.Where(c => !c.Passed).Select(c => $"{c.Code}: {string.Join(" ", c.Findings)}"));
        if (g.Audit is not { RegisterStatus: RegisterStatus.Recorded })
        {
            text = "Not in the decision register. " + text;
        }

        return Event(OrderEventTypes.GovernanceCompleted, OrderEventCategories.GovernanceDecision, System, !g.Evaluated ? "Unavailable" : g.Cleared ? "Allowed" : "Denied", text, candidate.Offer,
            !g.Evaluated ? GovernanceUnavailable : g.Cleared ? null : Reasons(failed), g.Audit?.GovernanceDecisionId, view);
    }

    private RequestEvent Ready(ProcurementRunResponse run, ProposalOffer offer, ProposalGovernanceSummary g)
    {
        var refused = RefusedOf(run);
        return g is { Evaluated: true, Cleared: true }
            ? Event(OrderEventTypes.RecommendationCleared, OrderEventCategories.GovernanceDecision, System, "Allowed",
                $"{Name(offer)} was recommended and may be submitted. Nobody has approved it and no order was made.", offer, null, g.Audit?.GovernanceDecisionId, others: refused)
            : Event(OrderEventTypes.RecommendationBlocked, OrderEventCategories.GovernanceDecision, System, "Blocked",
                $"{Name(offer)} was found, but governance does not clear it. No order was made.", offer, g.Evaluated ? Reasons(Failed(g)) : GovernanceUnavailable, g.Audit?.GovernanceDecisionId, others: refused);
    }

    private RequestEvent Blocked(ProcurementRunResponse run)
    {
        var governed = run.GovernedCandidates;
        var reasons = governed.SelectMany(c =>
        {
            var rules = Failed(c.Governance);
            var own = c.Offer.Checks.Where(x => x.Status == ValidationStatus.Failed && Checks.ContainsKey(x.Code)).Select(x => Checks[x.Code])
                .Where(x => x.Rule is null || !rules.Contains(x.Rule)).Select(x => x.Reason);
            return rules.Concat(own).Concat(c.Governance.Evaluated ? [] : [GovernanceUnavailable]);
        }).Distinct(StringComparer.Ordinal).ToList();
        var only = governed.Count == 1 ? governed[0] : null;
        return Event(OrderEventTypes.RecommendationBlocked, OrderEventCategories.GovernanceDecision, System, "Blocked",
            $"Nothing was recommended and no order was made. Refused: {string.Join("; ", governed.Select(c => $"{Name(c.Offer)}: {Why(c.Offer)}"))}",
            only?.Offer, Reasons(reasons), only?.Governance.Audit?.GovernanceDecisionId, others: RefusedOf(run));
    }

    private static string Why(ProposalOffer offer) => string.Join(" ", offer.Checks.Where(c => c.Status == ValidationStatus.Failed).Select(c => c.Message));

    private static List<string> Failed(ProposalGovernanceSummary g) => g.Conditions.Where(c => !c.Passed).Select(c => c.Code).ToList();

    /// <summary>Every matching product that was refused, with the backend's reasons: also those that governance was not asked about.</summary>
    private static List<object> RefusedOf(ProcurementRunResponse run) =>
        run.RejectedCandidates.Where(o => o.Checks.Any(c => c is { Code: "relevance", Status: ValidationStatus.Passed }))
            .Select(object (o) => new { o.ProductId, o.Sku, o.ProductName, o.SupplierId, o.SupplierName, SupplierStatus = o.SupplierStatus.ToString(), Refused = o.Checks.Where(c => c.Status == ValidationStatus.Failed).Select(c => c.Code) })
            .ToList();

    private static string Name(ProposalOffer o) => $"{o.ProductName} ({o.Sku}) from {o.SupplierName}";

    /// <summary>As many whole codes as fit the column. The details hold all of them.</summary>
    private static string Reasons(IEnumerable<string> codes) =>
        codes.Order(StringComparer.Ordinal).Aggregate(string.Empty, (text, code) => text.Length == 0 ? code : text.Length + code.Length + 2 <= 64 ? $"{text}, {code}" : text);

    private RequestEvent Event(
        string type, string category, OrderActor actor, string outcome, string summary, ProposalOffer? offer, string? reasonCode = null, string? decisionId = null,
        GovernanceResultView? result = null, IReadOnlyList<object>? others = null)
    {
        var subject = new RequestSubjectView(_request!.Key, _request.Department, _request.CostCentreCode, offer?.ProductId, offer?.Sku, offer?.ProductName, offer?.SupplierId, offer?.SupplierName,
            offer?.SupplierStatus.ToString(), offer?.RequestedQuantity, offer?.TotalCents, offer?.Currency);
        return new RequestEvent(journal.NewRequestEvent(type, category, actor, outcome, summary, Details(result, subject, others), reasonCode, decisionId), offer?.ProductId, offer?.SupplierId);
    }

    /// <summary>The governance result has the same fields as in an event of an order, so that both are read by the same code. The subject is added to it.</summary>
    private static string Details(GovernanceResultView? result, RequestSubjectView subject, IReadOnlyList<object>? others = null)
    {
        var details = result is null ? [] : JsonSerializer.SerializeToNode(result)!.AsObject();
        details["Subject"] = JsonSerializer.SerializeToNode(subject);
        if (others is { Count: > 0 })
        {
            details["RefusedProducts"] = JsonSerializer.SerializeToNode(others);
        }

        return details.ToJsonString();
    }

    /// <summary>What an event row says it is about, or null when it does not say it.</summary>
    public static RequestSubjectView? SubjectOf(AuditEvent row)
    {
        try
        {
            using var details = JsonDocument.Parse(row.DetailsJson ?? "{}");
            return details.RootElement.ValueKind == JsonValueKind.Object && details.RootElement.TryGetProperty("Subject", out var subject) ? subject.Deserialize<RequestSubjectView>() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // ------------------------------------------------------------------ saving

    /// <summary>The same event for another attempt. It gets a new id: the ledger may already have the first one, marked as not applied.</summary>
    private static RequestEvent Again(RequestEvent e) => e with
    {
        Row = new AuditEvent
        {
            EventId = Guid.NewGuid().ToString("D"), OccurredAtUtc = e.Row.OccurredAtUtc, EventType = e.Row.EventType, Category = e.Row.Category, ActorId = e.Row.ActorId, ActorType = e.Row.ActorType,
            ActorRole = e.Row.ActorRole, Outcome = e.Row.Outcome, ReasonCode = e.Row.ReasonCode, Summary = e.Row.Summary, DetailsJson = e.Row.DetailsJson, DecisionId = e.Row.DecisionId,
            CorrelationId = e.Row.CorrelationId,
        },
    };

    /// <summary>Null when nothing was saved. Otherwise the id of the saved recommendation, or an empty text when there was none to save.</summary>
    private async Task<string?> TryCommitAsync(IReadOnlyList<RequestEvent> events, Func<Recommendation?>? recommend)
    {
        var request = _request!;
        try
        {
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            var saved = recommend?.Invoke();
            if (saved is not null)
            {
                events[^1].Row.SnapshotHash = saved.ProposalHash; // which proposal the last event is about
            }

            await journal.CommitRequestAsync(transaction, request, events, CancellationToken.None);
            return saved?.Id ?? string.Empty;
        }
        catch (Exception ex)
        {
            // Nothing of this attempt may be saved by a later step of the same request.
            db.ChangeTracker.Clear();
            logger.LogError("The evidence of request {Request} could not be recorded ({ErrorType}). Nothing can be submitted from it.", request.Key, ex.GetType().Name);
            if (ex is not OrderLedgerException) // the journal has already reported a ledger that refused
            {
                await journal.RecordSecurityAsync(SecurityEventTypes.EvidenceLedgerFailure, _requester?.Id, $"{request.Key} NOT_RECORDED");
            }

            return null;
        }
    }

    /// <summary>A cost centre code is typed by a person and may be any text. Only one that can be an entry in the ledger is taken over.</summary>
    private static string? Plain(string? code) => TextSanitizer.Clean(code, 40)?.Replace('\n', ' ') is { Length: > 0 } text && text.All(c => !char.IsSurrogate(c)) ? text : null;
}
