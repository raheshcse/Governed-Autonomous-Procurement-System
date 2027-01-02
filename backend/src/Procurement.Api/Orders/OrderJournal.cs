using System.Security.Cryptography;
using System.Text;
using AuditLedger.Format;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Orders;

public static class OrderEventTypes
{
    public const string Created = "OrderCreated";
    public const string Submitted = "OrderSubmitted";
    public const string GovernanceStarted = "GovernanceEvaluationStarted";
    public const string GovernanceCompleted = "GovernanceEvaluationCompleted";
    public const string GovernanceDenied = "GovernanceDenied";

    // The check between the human approval and the execution. It is the same check, but what it protects is different: an order that a person has already approved.
    public const string RevalidationStarted = "GovernanceRevalidationStarted";
    public const string RevalidationCompleted = "GovernanceRevalidationCompleted";

    /// <summary>Whether an event of this type holds the result of a governance check of an order or a request.</summary>
    public static bool IsGovernanceResult(string type) => type is GovernanceCompleted or RevalidationCompleted;
    public const string EnteredApprovalQueue = "EnteredApprovalQueue";
    public const string ReviewStarted = "ApprovalReviewStarted";
    public const string Approved = "OrderApproved";
    public const string Rejected = "OrderRejected";
    public const string ApprovalVerified = "ApprovalVerified";
    public const string ExecutionAuthorised = "ExecutionAuthorised";
    public const string ExecutionStarted = "ExecutionStarted";
    public const string ExecutionCompleted = "ExecutionCompleted";
    public const string ExecutionFailed = "ExecutionFailed";
    public const string Cancelled = "OrderCancelled";
    public const string ActionRefused = "OrderActionRefused";
    public const string DuplicateBlocked = "DuplicateSubmissionBlocked";
    public const string NotApplied = "TransitionNotApplied";

    // A request for a recommendation. It has the governance events above as well. It is not an order and may never become one.
    public const string RecommendationRequested = "RecommendationRequested";

    /// <summary>Governance cleared the recommendation. Nobody has approved or ordered anything.</summary>
    public const string RecommendationCleared = "RecommendationCleared";

    /// <summary>Nothing may be submitted as it is: a rule, or the lack of a result, is in the way.</summary>
    public const string RecommendationBlocked = "RecommendationBlocked";

    /// <summary>The submission of a recommendation was refused, so there is no order that could hold the refusal.</summary>
    public const string SubmissionRefused = "OrderSubmissionRefused";
}

/// <summary>Keeps apart what a person decided, what governance found, what a signature check showed, what the system did, and what looks like an attack.</summary>
public static class OrderEventCategories
{
    public const string HumanAction = "HumanAction";
    public const string HumanApproval = "HumanApproval";
    public const string GovernanceDecision = "GovernanceDecision";
    public const string CryptographicVerification = "CryptographicVerification";
    public const string SystemOperation = "SystemOperation";
    public const string SecurityIncident = "SecurityIncident";
}

public sealed record OrderActor(string Id, ActorType Type, string? Role)
{
    public static readonly OrderActor System = new("system:order-workflow", ActorType.System, null);
}

/// <summary>The request that an event without an order belongs to. The id is that of the agent run, which is also the id of the saved recommendation and is in the governance decision.</summary>
public sealed record RequestReference(string RunId, string? Department, string? CostCentreCode)
{
    public string Key => KeyOf(RunId);

    public static string KeyOf(string runId) => OrderEvidenceLedger.RequestPrefix + runId;
}

/// <summary>An event of a request, with the two references that its ledger entry has in addition to the row's own fields.</summary>
public sealed record RequestEvent(AuditEvent Row, int? ProductId = null, int? SupplierId = null);

/// <summary>One per request: it ties together every event and log line that the request caused. It is also sent back in the X-Correlation-Id header.</summary>
public sealed class RequestCorrelation
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
}

/// <summary>
/// The only way an order event is recorded. An event goes to two places that have to agree: a row in the database (for reading) and an entry in the order evidence ledger
/// that holds the hash of that row. The change to the order is committed only after the ledger accepted the entry: no evidence, no change.
/// </summary>
public sealed class OrderJournal(
    ProcurementDbContext db,
    OrderEvidenceLedger ledger,
    SecurityEventLog security,
    TimeProvider time,
    RequestCorrelation correlation,
    ILogger<OrderJournal> logger)
{
    public DateTime Now => time.GetUtcNow().UtcDateTime;

    public AuditEvent NewEvent(Order order, string type, string category, OrderActor actor, string outcome, string summary, string? reasonCode = null, string? details = null, string? decisionId = null) => new()
    {
        EventId = Guid.NewGuid().ToString("D"),
        OccurredAtUtc = time.GetUtcNow().UtcDateTime,
        EventType = type,
        Category = category,
        ActorId = actor.Id,
        ActorType = actor.Type,
        ActorRole = actor.Role,
        OrderId = order.Id,
        OrderVersion = order.Version,
        SnapshotHash = order.ContentHash,
        Outcome = outcome,
        ReasonCode = reasonCode,
        Summary = summary.Length > 500 ? summary[..500] : summary,
        DetailsJson = details,
        DecisionId = decisionId,
        CorrelationId = correlation.Id,
    };

    /// <summary>An event about a request, before or without an order.</summary>
    public AuditEvent NewRequestEvent(string type, string category, OrderActor actor, string outcome, string summary, string details, string? reasonCode = null, string? decisionId = null, string? proposalHash = null) => new()
    {
        EventId = Guid.NewGuid().ToString("D"),
        OccurredAtUtc = time.GetUtcNow().UtcDateTime,
        EventType = type,
        Category = category,
        ActorId = actor.Id,
        ActorType = actor.Type,
        ActorRole = actor.Role,
        SnapshotHash = proposalHash,
        Outcome = outcome,
        ReasonCode = reasonCode,
        Summary = summary.Length > 500 ? summary[..500] : summary,
        DetailsJson = details,
        DecisionId = decisionId,
        CorrelationId = correlation.Id,
    };

    /// <summary>The hash of everything an event row says. The ledger holds it, so a later change of the row can be noticed.</summary>
    /// <param name="subject">The order number, or for a row without an order the reference of the request.</param>
    public static string HashOf(AuditEvent e, string subject) => CanonicalJson.Hash(new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["eventId"] = e.EventId,
        ["eventType"] = e.EventType,
        [e.OrderId is null ? "requestId" : "orderNumber"] = subject,
        ["orderVersion"] = e.OrderVersion,
        ["snapshotHash"] = e.SnapshotHash,
        ["actorId"] = e.ActorId,
        ["actorType"] = e.ActorType.ToString(),
        ["actorRole"] = e.ActorRole,
        ["category"] = e.Category,
        ["outcome"] = e.Outcome,
        ["reasonCode"] = e.ReasonCode,
        ["summary"] = Plain(e.Summary),
        ["details"] = e.DetailsJson is null ? null : Hashing.Sha256Hex(Encoding.UTF8.GetBytes(e.DetailsJson)),
        ["decisionId"] = e.DecisionId,
        ["correlationId"] = e.CorrelationId,
        ["occurredAt"] = Times.Text(Utc(e.OccurredAtUtc)),
    });

    public static DateTimeOffset Utc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    /// <summary>
    /// Saves the changes already made to tracked entities, records the events, and commits the transaction. If the ledger refuses, nothing is committed and
    /// <see cref="OrderLedgerException"/> is thrown.
    /// </summary>
    public Task CommitAsync(IDbContextTransaction transaction, Order order, IReadOnlyList<AuditEvent> events, CancellationToken cancellationToken) =>
        CommitAsync(transaction, order.OrderNumber, events.Select(e => (e, Payload(e, order.OrderNumber))).ToList(),
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["orderVersion"] = (long)order.Version }, cancellationToken);

    /// <summary>The same for a request: with the same order of steps, the same ledger and the same rule that nothing is saved without its evidence.</summary>
    public Task CommitRequestAsync(IDbContextTransaction transaction, RequestReference request, IReadOnlyList<RequestEvent> events, CancellationToken cancellationToken) =>
        CommitAsync(transaction, request.Key, events.Select(e => (e.Row, Payload(e, request))).ToList(),
            new Dictionary<string, object?>(StringComparer.Ordinal) { ["department"] = request.Department, ["costCentre"] = request.CostCentreCode }, cancellationToken);

    /// <param name="subjectFacts">What a "not applied" mark says about the subject.</param>
    private async Task CommitAsync(
        IDbContextTransaction transaction, string subject, IReadOnlyList<(AuditEvent Row, Dictionary<string, object?> Payload)> recorded, IReadOnlyDictionary<string, object?> subjectFacts,
        CancellationToken cancellationToken)
    {
        var events = recorded.Select(r => r.Row).ToList();
        // First the change itself: a conflict (somebody else acted on it, a second decision) shows up here, before anything is written to the ledger.
        await db.SaveChangesAsync(cancellationToken);
        var highest = await db.AuditEvents.MaxAsync(e => (int?)e.LedgerSequence, cancellationToken);
        IReadOnlyList<OrderLedgerEntry> entries;
        try
        {
            entries = await ledger.AppendAsync(subject, recorded.Select(r => r.Payload).ToList(), highest, CancellationToken.None);
        }
        catch (OrderLedgerException ex)
        {
            logger.LogError("Order evidence could not be written ({Code}) for {OrderNumber}; the change is not made. Correlation {CorrelationId}.", ex.Code, subject, correlation.Id);
            await RecordSecurityAsync(SecurityEventTypes.EvidenceLedgerFailure, events.FirstOrDefault()?.ActorId, $"{subject} {ex.Code} correlation={correlation.Id}");
            OrderMetrics.Refusal(ex.Code);
            throw;
        }

        try
        {
            foreach (var e in events)
            {
                var entry = entries.Single(x => Equals(x.Payload.GetValueOrDefault("eventId"), e.EventId));
                e.LedgerEntryId = entry.EntryId;
                e.LedgerSequence = entry.Sequence;
                db.AuditEvents.Add(e);
            }

            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            // The ledger has the events but the database does not have the change. Say so in the ledger; the evidence view also shows the unmatched entries.
            logger.LogError("The order change for {OrderNumber} was not committed after its evidence was written ({ErrorType}).", subject, ex.GetType().Name);
            await TryMarkNotAppliedAsync(subject, events, subjectFacts);
            throw;
        }

        foreach (var e in events)
        {
            OrderMetrics.Event(e.EventType);
            logger.LogInformation("Order event {EventType} {Outcome} for {OrderNumber} by {ActorType} {ActorRole}. Event {EventId}, correlation {CorrelationId}.",
                e.EventType, e.Outcome, subject, e.ActorType, e.ActorRole ?? "-", e.EventId, e.CorrelationId);
        }
    }

    public async Task RecordSecurityAsync(string type, string? userId, string detail)
    {
        try
        {
            await security.WriteAsync(type, userId, detail);
        }
        catch (Exception ex)
        {
            logger.LogError("A security event of type {Type} could not be recorded ({ErrorType}).", type, ex.GetType().Name);
        }
    }

    private async Task TryMarkNotAppliedAsync(string subject, IReadOnlyList<AuditEvent> events, IReadOnlyDictionary<string, object?> subjectFacts)
    {
        try
        {
            var payloads = events.Select(e => new Dictionary<string, object?>(subjectFacts, StringComparer.Ordinal)
            {
                ["eventId"] = Guid.NewGuid().ToString("D"), ["eventType"] = OrderEventTypes.NotApplied,
                ["reasonCode"] = e.EventId, ["correlationId"] = correlation.Id, ["occurredAt"] = Times.Text(time.GetUtcNow()),
            }).ToList<IReadOnlyDictionary<string, object?>>();
            await ledger.AppendAsync(subject, payloads, null, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogError("The unfinished change of {OrderNumber} could not be marked in the ledger ({ErrorType}).", subject, ex.GetType().Name);
        }
    }

    private static Dictionary<string, object?> Payload(AuditEvent e, string orderNumber) => new(Common(e, orderNumber), StringComparer.Ordinal) { ["orderVersion"] = (long)(e.OrderVersion ?? 0) };

    private static Dictionary<string, object?> Payload(RequestEvent e, RequestReference request) => new(Common(e.Row, request.Key), StringComparer.Ordinal)
    {
        ["department"] = request.Department,
        ["costCentre"] = request.CostCentreCode,
        ["productId"] = e.ProductId,
        ["supplierId"] = e.SupplierId,
    };

    private static Dictionary<string, object?> Common(AuditEvent e, string subject) => new(StringComparer.Ordinal)
    {
        ["eventId"] = e.EventId,
        ["eventType"] = e.EventType,
        ["snapshotHash"] = e.SnapshotHash,
        ["actorId"] = e.ActorId,
        ["actorRole"] = e.ActorRole,
        ["outcome"] = e.Outcome,
        ["reasonCode"] = e.ReasonCode,
        ["correlationId"] = e.CorrelationId,
        ["decisionId"] = e.DecisionId,
        ["occurredAt"] = Times.Text(Utc(e.OccurredAtUtc)),
        ["recordHash"] = HashOf(e, subject),
    };

    /// <summary>Summaries can quote a person's words. Broken text is replaced before hashing, so that the hash is the same after a round trip through the database.</summary>
    private static string Plain(string text) => Encoding.UTF8.GetString(Encoding.UTF8.GetBytes(text));
}
