using Microsoft.EntityFrameworkCore;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Audit;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Orders;

/// <summary>What checking one piece of evidence showed. Nothing is "Verified" because a query worked.</summary>
public static class EvidenceStates
{
    public const string Verified = "Verified";
    public const string Altered = "Altered";
    public const string Missing = "Missing";
    public const string NotInLedger = "NotInLedger";
    public const string LedgerUnavailable = "LedgerUnavailable";
    public const string NotVerified = "NotVerified";
    public const string NotApplicable = "NotApplicable";
    public const string Unavailable = "Unavailable";
    public const string Unconfirmed = "Unconfirmed";
}

public sealed record LedgerStatusView(bool Sound, string? Problem, int Entries, long? CheckpointSequence, string? CheckpointKeyId);

public sealed record EventEvidenceView(
    string? EventId, string EventType, string Category, DateTime OccurredAtUtc, string Actor, string? ActorRole, string Outcome, string? ReasonCode, string Summary,
    string? CorrelationId, string? GovernanceDecisionId, string? LedgerEntryId, int? LedgerSequence, string Integrity);

public sealed record ApprovalEvidenceView(
    string Decision, string Approver, string? ApproverRole, long? AuthorityLimitCents, string? AuthorityDepartment, string? AuthorityCostCentre, DateTime DecidedAtUtc,
    string? Reason, string SnapshotHash, string? GovernanceDecisionId, string? SigningKeyId, string Signature, bool Superseded);

public sealed record DecisionEvidenceView(
    string DecisionId, string Stage, string Outcome, bool Cleared, string? SpecificationName, string? SpecificationVersion, string Register, string? LedgerPersistence,
    IReadOnlyList<GovernanceConditionView> Conditions);

public sealed record CompletenessItem(string Evidence, bool Present);

public sealed record OrderEvidenceView(
    int OrderId, string OrderNumber, string Status, string RequesterUserId, string Requester, string SnapshotHash, string Snapshot, string SnapshotIntegrity,
    string QueueBinding, LedgerStatusView Ledger, IReadOnlyList<EventEvidenceView> Events, IReadOnlyList<string> LedgerOnlyEntries,
    IReadOnlyList<ApprovalEvidenceView> Approvals, IReadOnlyList<DecisionEvidenceView> GovernanceDecisions, string? SimulationReference,
    IReadOnlyList<CompletenessItem> Completeness, string Overall, IReadOnlyList<string> Problems, DateTime CheckedAtUtc);

/// <summary>
/// Puts together everything recorded about orders and checks it: the stored content against its hash, each event row against the ledger, each approval against its
/// signature, and whether the evidence the status calls for is there at all. It reads only.
/// </summary>
public sealed class OrderEvidenceService(
    ProcurementDbContext db,
    OrderEvidenceLedger ledger,
    IOrderSigner signer,
    OrderQueries queries,
    IGovernanceDecisionRegister register,
    TimeProvider time,
    ILogger<OrderEvidenceService> logger)
{
    public async Task<OrderEvidenceView> ForAsync(Order order, CancellationToken cancellationToken) => (await ForManyAsync([order], cancellationToken)).Views.Single();

    /// <summary>The ledger is read and verified once, however many orders are asked for.</summary>
    public async Task<(LedgerStatusView Ledger, IReadOnlyList<OrderEvidenceView> Views)> ForManyAsync(IReadOnlyList<Order> orders, CancellationToken cancellationToken)
    {
        var ids = orders.Select(o => o.Id).ToList();
        var highest = await db.AuditEvents.MaxAsync(e => (int?)e.LedgerSequence, cancellationToken);
        var (verification, entries) = await ledger.ReadAsync(orders.Select(o => o.OrderNumber).ToList(), highest, cancellationToken);
        var status = new LedgerStatusView(verification.Sound, verification.Problem, verification.Entries, verification.CheckpointSequence, verification.CheckpointSigner);

        var events = (await db.AuditEvents.AsNoTracking().Where(e => e.OrderId != null && ids.Contains(e.OrderId.Value)).OrderBy(e => e.Id).ToListAsync(cancellationToken))
            .ToLookup(e => e.OrderId!.Value);
        var approvals = (await db.ApprovalRecords.AsNoTracking().Where(a => ids.Contains(a.OrderId) && a.ApproverUserId != null).OrderBy(a => a.Id).ToListAsync(cancellationToken))
            .ToLookup(a => a.OrderId);
        var executions = await db.SimulatedExecutions.AsNoTracking().Where(x => ids.Contains(x.OrderId)).ToDictionaryAsync(x => x.OrderId, cancellationToken);
        var names = await queries.NamesAsync(
            events.SelectMany(g => g.Select(e => e.ActorId)).Concat(approvals.SelectMany(g => g.Select(a => a.ApproverUserId))).Concat(orders.Select(o => o.RequesterUserId)),
            cancellationToken);

        var views = new List<OrderEvidenceView>(orders.Count);
        foreach (var order in orders)
        {
            var mine = entries.GetValueOrDefault(order.OrderNumber) ?? [];
            views.Add(await AssessAsync(order, status, mine, events[order.Id].ToList(), approvals[order.Id].ToList(), executions.GetValueOrDefault(order.Id), names, cancellationToken));
        }

        return (status, views);
    }

    private async Task<OrderEvidenceView> AssessAsync(
        Order order, LedgerStatusView status, IReadOnlyList<OrderLedgerEntry> entries, IReadOnlyList<AuditEvent> events, IReadOnlyList<ApprovalRecord> approvals,
        SimulatedExecution? execution, IReadOnlyDictionary<string, string> names, CancellationToken cancellationToken)
    {
        var problems = new List<string>();
        if (!status.Sound)
        {
            problems.Add($"The order evidence ledger could not be verified ({status.Problem}).");
        }

        var intact = OrderSnapshot.IsIntact(order);
        if (!intact)
        {
            problems.Add("The stored order does not match its hash.");
        }

        var byEvent = entries.Where(x => x.Payload.GetValueOrDefault("eventId") is string)
            .GroupBy(x => (string)x.Payload["eventId"]!).ToDictionary(g => g.Key, g => g.ToList());
        var rows = new List<EventEvidenceView>(events.Count);
        foreach (var e in events)
        {
            var integrity = !status.Sound ? EvidenceStates.LedgerUnavailable
                : e.EventId is null || !byEvent.TryGetValue(e.EventId, out var found) || found.Count != 1 ? EvidenceStates.NotInLedger
                : Equals(found[0].Payload.GetValueOrDefault("recordHash"), OrderJournal.HashOf(e, order.OrderNumber)) && found[0].EntryId == e.LedgerEntryId ? EvidenceStates.Verified
                : EvidenceStates.Altered;
            if (status.Sound && integrity != EvidenceStates.Verified)
            {
                problems.Add($"Event {e.EventType} is {integrity}.");
            }

            rows.Add(new EventEvidenceView(e.EventId, e.EventType, e.Category ?? string.Empty, OrderQueries.Utc(e.OccurredAtUtc),
                e.ActorType == ActorType.Human ? OrderQueries.Name(names, e.ActorId) : "system", e.ActorRole, e.Outcome ?? string.Empty, e.ReasonCode, e.Summary,
                e.CorrelationId, e.DecisionId, e.LedgerEntryId, e.LedgerSequence, integrity));
        }

        // What the ledger knows and the database does not: a removed row, or a change that was never committed.
        var known = events.Select(e => e.EventId).ToHashSet();
        var abandoned = entries.Where(x => Equals(x.Payload.GetValueOrDefault("eventType"), OrderEventTypes.NotApplied))
            .Select(x => x.Payload.GetValueOrDefault("reasonCode") as string).ToHashSet();
        var ledgerOnly = entries
            .Where(x => !Equals(x.Payload.GetValueOrDefault("eventType"), OrderEventTypes.NotApplied))
            .Where(x => x.Payload.GetValueOrDefault("eventId") is string id && !known.Contains(id))
            .Select(x => $"{x.Payload.GetValueOrDefault("eventType")} at sequence {x.Sequence}" + (abandoned.Contains(x.Payload["eventId"] as string) ? " (marked as not applied)" : string.Empty))
            .ToList();
        if (ledgerOnly.Any(t => !t.EndsWith("(marked as not applied)", StringComparison.Ordinal)))
        {
            problems.Add("The ledger holds events that the database does not have.");
        }

        var queued = entries.Where(x => Equals(x.Payload.GetValueOrDefault("eventType"), OrderEventTypes.EnteredApprovalQueue)).ToList();
        var binding = !status.Sound ? EvidenceStates.LedgerUnavailable
            : queued.Count == 0 ? EvidenceStates.NotApplicable
            : queued.All(x => Equals(x.Payload.GetValueOrDefault("snapshotHash"), order.ContentHash)) ? EvidenceStates.Verified
            : EvidenceStates.Altered;
        if (binding == EvidenceStates.Altered)
        {
            problems.Add("The order differs from the content that governance cleared.");
        }

        var approvalViews = new List<ApprovalEvidenceView>(approvals.Count);
        foreach (var a in approvals)
        {
            var valid = ApprovalSignature.Matches(a, order, signer) ? EvidenceStates.Verified : EvidenceStates.Altered;
            if (valid != EvidenceStates.Verified)
            {
                problems.Add($"The signature of the {a.Decision} decision does not match the order.");
            }

            approvalViews.Add(new ApprovalEvidenceView(a.Decision.ToString(), OrderQueries.Name(names, a.ApproverUserId), a.ApproverRole, a.AuthorityLimitCents,
                a.AuthorityDepartment, a.AuthorityCostCentre, OrderQueries.Utc(a.DecidedAtUtc), a.Comment, a.ContentHash, a.GovernanceDecisionId, a.SigningKeyId, valid, a.IsSuperseded));
        }

        var decisions = new List<DecisionEvidenceView>();
        foreach (var check in events.Select(OrderQueries.Parse).OfType<GovernanceResultView>().Where(c => c.DecisionId is not null))
        {
            GovernanceDecisionRecord? record = null;
            var registered = EvidenceStates.Missing;
            try
            {
                record = await register.FindAsync(check.DecisionId!, cancellationToken);
                registered = record is null ? EvidenceStates.Missing : "Recorded";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("The governance register could not be read ({ErrorType}).", ex.GetType().Name);
                registered = EvidenceStates.NotVerified;
            }

            if (registered != "Recorded")
            {
                problems.Add($"Governance decision {check.DecisionId} is not confirmed in the audit register.");
            }

            decisions.Add(new DecisionEvidenceView(check.DecisionId!, check.Stage, check.Outcome, check.Cleared, record?.SpecificationName, record?.SpecificationVersion,
                registered, record?.LatestPersistenceStatus.ToString(), check.Conditions));
        }

        var completeness = Completeness(order, events, approvals, execution);
        problems.AddRange(completeness.Where(c => !c.Present).Select(c => $"Missing: {c.Evidence}."));

        return new OrderEvidenceView(
            order.Id, order.OrderNumber, order.Status.ToString(), order.RequesterUserId!, OrderQueries.Name(names, order.RequesterUserId), order.ContentHash,
            OrderSnapshot.Canonical(order), intact ? EvidenceStates.Verified : EvidenceStates.Altered, binding, status, rows, ledgerOnly, approvalViews, decisions,
            execution?.SimulationReference, completeness, problems.Count == 0 ? EvidenceStates.Verified : EvidenceStates.NotVerified, problems, time.GetUtcNow().UtcDateTime);
    }

    /// <summary>The evidence the order's status says must exist.</summary>
    private static List<CompletenessItem> Completeness(Order order, IReadOnlyList<AuditEvent> events, IReadOnlyList<ApprovalRecord> approvals, SimulatedExecution? execution)
    {
        bool Has(string type) => events.Any(e => e.EventType == type);
        var items = new List<CompletenessItem> { new("submission by the requester", Has(OrderEventTypes.Submitted)) };
        var status = order.Status;
        var queued = Has(OrderEventTypes.EnteredApprovalQueue);
        var approved = status is OrderStatus.Approved or OrderStatus.ExecutionPending or OrderStatus.Executing or OrderStatus.Executed or OrderStatus.ExecutionFailed;

        if (status is not (OrderStatus.Submitted or OrderStatus.GovernancePending or OrderStatus.Cancelled))
        {
            items.Add(new("governance result", events.Any(e => OrderEventTypes.IsGovernanceResult(e.EventType))));
        }

        if (status == OrderStatus.GovernanceDenied)
        {
            items.Add(new("governance denial", Has(OrderEventTypes.GovernanceDenied)));
        }

        if (status == OrderStatus.PendingApproval || approved)
        {
            items.Add(new("entry into the approval queue", queued));
        }

        if (approved)
        {
            items.Add(new("human approval record", approvals.Count(a => a.Decision == ApprovalDecision.Approved && !a.IsSuperseded) == 1));
            items.Add(new("approval event", Has(OrderEventTypes.Approved)));
        }
        else if (Has(OrderEventTypes.Approved))
        {
            // It was approved and then stopped or cancelled. What the person decided must still be there.
            items.Add(new("human approval record", approvals.Any(a => a.Decision == ApprovalDecision.Approved)));
        }

        if (status == OrderStatus.Rejected)
        {
            items.Add(new("rejection record with a reason", approvals.Any(a => a.Decision == ApprovalDecision.Rejected && !string.IsNullOrWhiteSpace(a.Comment))));
        }

        if (status == OrderStatus.Executed)
        {
            items.Add(new("governance clearance after the approval", events.Any(e => OrderQueries.Parse(e) is { Stage: OrderService.Execution, Cleared: true })));
            items.Add(new("execution authorisation", Has(OrderEventTypes.ExecutionAuthorised)));
            items.Add(new("execution attempt", Has(OrderEventTypes.ExecutionStarted)));
            items.Add(new("execution result", Has(OrderEventTypes.ExecutionCompleted) && execution is not null));
        }

        if (status == OrderStatus.ExecutionFailed)
        {
            items.Add(new("execution failure", Has(OrderEventTypes.ExecutionFailed)));
        }

        if (status == OrderStatus.Cancelled)
        {
            items.Add(new("cancellation", Has(OrderEventTypes.Cancelled)));
        }

        return items;
    }
}
