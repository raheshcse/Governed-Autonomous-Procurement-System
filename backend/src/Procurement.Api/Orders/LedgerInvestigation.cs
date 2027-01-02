using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Audit;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Orders;

/// <summary>What the Auditor asked to see. Every value is optional.</summary>
public sealed record LedgerEventFilter(
    string? OrderNumber = null, string? EventType = null, string? Actor = null, string? Outcome = null, string? Evidence = null,
    DateTimeOffset? From = null, DateTimeOffset? To = null);

/// <summary>What an Auditor may investigate. A request has no order that could say so, so the rule is asked with the department and the cost centre of its ledger entry.</summary>
public sealed record LedgerScope(IReadOnlyList<Order> Orders, Func<string?, string?, Task<bool>> MayReadRequestAsync);

/// <summary>
/// One ledger entry with the result of comparing it with its evidence row. Outcome, reason and actor are shown only when the two agree. <see cref="Actor"/> is the kind of
/// actor (a role or "System"), not a person: the person is shown in the detail of one event.
/// <see cref="RequestId"/> is there for an event of a request for a recommendation. Such an event has an order only if one was made from it.
/// </summary>
public sealed record LedgerEventView(
    int Sequence, string EntryId, string? EventId, string? OrderNumber, string EventType, DateTimeOffset? OccurredAtUtc,
    string EvidenceState, string? Outcome, string? ReasonCode, int? OrderId, string? Actor, string? GovernanceDecisionId, string? RequestId = null);

/// <summary>An evidence row that names a ledger entry which cannot be read or is not there.</summary>
public sealed record UnavailableEventView(string? OrderNumber, string EventType, DateTimeOffset OccurredAtUtc, string? RequestId = null);

/// <summary>
/// Counts over everything in the Auditor's scope, whatever the filter. A number that could not be established is null, never zero: with a ledger that does not verify, nothing is
/// known about single entries, and every evidence row counts as unavailable.
/// </summary>
public sealed record LedgerSummaryView(
    int? LedgerEvents, int? Verified, int? Altered, int? Unconfirmed, int Unavailable, int RelatedOrders,
    IReadOnlyList<UnavailableEventView> UnavailableEvents, IReadOnlyList<string> EventTypes, IReadOnlyList<string> Outcomes, IReadOnlyList<string> Actors);

/// <summary>A page of Auditor-visible ledger events and the status of whole-ledger verification.</summary>
public sealed record LedgerEventsPageView(
    string LedgerState, string? VerificationProblem, IReadOnlyList<LedgerEventView> Events, int? NextBeforeSequence, int? NextAfterSequence = null,
    int? MatchingEvents = null, LedgerSummaryView? Summary = null);

/// <summary>What the ledger entry itself says, which can differ from the evidence row.</summary>
public sealed record LedgerRecordedView(string? EventType, string? Outcome, string? ReasonCode, string? ActorRole, string? OccurredAt);

public sealed record LedgerEventInformationView(
    string Actor, string ActorType, string? ActorRole, string Category, string Summary, string? CorrelationId, int? OrderVersion,
    RequestSubjectView? Subject = null);

public sealed record SignatureView(string State, string? KeyId, string Algorithm, string Signs);

public sealed record LedgerEventIntegrityView(
    string HashChain, string RecordHash, string? CurrentRecordHash, IReadOnlyList<string> Differences, string EntryHash, string PreviousEntryHash, string? SnapshotHash,
    string EntrySignature, SignatureView Checkpoint, long? CheckpointSequence, bool CoveredByCheckpoint, SignatureView? Decision, string Limits);

public sealed record LedgerEventGovernanceView(
    string DecisionId, string Register, string? Outcome, bool? OutcomeMatchesRegister, string? SpecificationName, string? SpecificationVersion, string? PolicyConfigurationHash,
    DateTimeOffset? EvaluatedAtUtc, string? LedgerPersistence, string Stage, string ConditionsEvidence, IReadOnlyList<GovernanceConditionView> Conditions);

public sealed record LedgerEventDetailView(
    string LedgerState, string? VerificationProblem, LedgerEventView? Event, LedgerRecordedView? Recorded, LedgerEventInformationView? Information,
    LedgerEventIntegrityView? Integrity, LedgerEventGovernanceView? Governance);

/// <summary>
/// The Auditor's investigation of the order evidence ledger. It reads only. The whole ledger is checked first (file, every record, the hash chain, the signed checkpoint, the
/// highest sequence the database knows); only then is an entry compared with its evidence row. If that check does not pass, no entry is shown as anything.
/// The work grows with the number of events in scope, because each one is compared; an answer never holds more than one page of events.
/// </summary>
public sealed class LedgerInvestigationService(
    ProcurementDbContext db,
    OrderEvidenceLedger ledger,
    IOrderSigner signer,
    OrderQueries queries,
    IGovernanceDecisionRegister register,
    ILogger<LedgerInvestigationService> logger)
{
    public const string SignatureAlgorithm = "ECDSA P-256 with SHA-256";
    internal const string NotSigned = "NotSigned";
    internal const string SystemActor = "System";
    private const int MaxUnavailableListed = 20;

    internal const string Limits =
        "A single entry is not signed. Its hash is linked to the entry before it, and the server signs a checkpoint of the last entry. " +
        "This shows later changes. It cannot show a change by somebody who controls the server, its files and its signing key.";

    /// <summary>An order, or a request with the order that was made from it, if the Auditor may see that one.</summary>
    private sealed record Subject(string Key, Order? Order, bool IsRequest)
    {
        public string? RequestId => IsRequest ? Key : null;
    }

    private sealed record Item(LedgerEventView View, OrderLedgerEntry Entry, AuditEvent? Row, Subject Subject);

    /// <param name="Rows">The evidence rows in the Auditor's scope.</param>
    /// <param name="Recorded">The ids of all events in the ledger, also of those outside the scope.</param>
    private sealed record Reading(OrderLedgerVerification Verification, IReadOnlyList<Item> Items, IReadOnlyList<AuditEvent> Rows, IReadOnlySet<string?> Recorded);

    public async Task<LedgerEventsPageView> ListAsync(
        LedgerScope scope, LedgerEventFilter filter, bool oldestFirst, int take, int? before, int? after, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(filter);
        var reading = await ReadAsync(scope, cancellationToken);
        var state = StateOf(reading.Verification);
        var summary = Summarise(reading, scope.Orders);
        if (!reading.Verification.Sound)
        {
            return new LedgerEventsPageView(state, reading.Verification.Problem, [], null, Summary: summary);
        }

        var matching = reading.Items.Select(i => i.View).Where(v => Matches(v, filter)).ToList();
        var rest = matching.Where(v => (before is null || v.Sequence < before) && (after is null || v.Sequence > after));
        var page = (oldestFirst ? rest.OrderBy(v => v.Sequence) : rest.OrderByDescending(v => v.Sequence)).Take(take + 1).ToList();
        var more = page.Count > take;
        page = page.Take(take).ToList();
        int? next = more ? page[^1].Sequence : null;
        return new LedgerEventsPageView(state, null, page, oldestFirst ? null : next, oldestFirst ? next : null, matching.Count, summary);
    }

    /// <summary>Everything about one entry, or null when there is no such entry in the Auditor's scope.</summary>
    public async Task<LedgerEventDetailView?> DetailAsync(LedgerScope scope, int sequence, CancellationToken cancellationToken)
    {
        var reading = await ReadAsync(scope, cancellationToken);
        var state = StateOf(reading.Verification);
        if (!reading.Verification.Sound)
        {
            return new LedgerEventDetailView(state, reading.Verification.Problem, null, null, null, null, null);
        }

        if (reading.Items.SingleOrDefault(i => i.View.Sequence == sequence) is not { } item)
        {
            return null;
        }

        var (view, entry, row, subject) = item;
        var payload = entry.Payload;
        string? Said(string key) => payload.GetValueOrDefault(key) as string;
        var names = await queries.NamesAsync([row?.ActorId], cancellationToken);
        var checkpoint = reading.Verification.CheckpointSequence;
        var integrity = new LedgerEventIntegrityView(
            EvidenceStates.Verified, Said("recordHash") ?? string.Empty, row is null ? null : OrderJournal.HashOf(row, subject.Key),
            view.EvidenceState == EvidenceStates.Altered && row is not null ? Differences(row, entry) : [], entry.EntryHash, entry.PreviousHash, Said("snapshotHash"), NotSigned,
            new SignatureView(EvidenceStates.Verified, reading.Verification.CheckpointSigner, SignatureAlgorithm, "the ledger id, the last sequence and the hash of the last entry"),
            checkpoint, checkpoint >= sequence, await DecisionSignatureAsync(subject.Order, view, row, cancellationToken), Limits);

        return new LedgerEventDetailView(state, null, view,
            new LedgerRecordedView(Said("eventType"), Said("outcome"), Said("reasonCode"), Said("actorRole"), Said("occurredAt")),
            row is null ? null : new LedgerEventInformationView(
                row.ActorType == ActorType.Human ? OrderQueries.Name(names, row.ActorId) : "system", row.ActorType.ToString(), row.ActorRole, row.Category ?? string.Empty,
                row.Summary, row.CorrelationId, row.OrderVersion, subject.IsRequest ? RecommendationEvidence.SubjectOf(row) : null),
            integrity, await GovernanceAsync(reading, view, cancellationToken));
    }

    private async Task<Reading> ReadAsync(LedgerScope scope, CancellationToken cancellationToken)
    {
        var orders = scope.Orders;
        // First the rows, then the ledger: an event that is recorded in between has its entry already, and never looks unavailable.
        var rows = await RowsAsync(orders, cancellationToken);
        var highest = await db.AuditEvents.MaxAsync(e => (int?)e.LedgerSequence, cancellationToken);
        var (verification, entries) = await ledger.ReadAsync(orders.Select(o => o.OrderNumber).ToList(), highest, cancellationToken, withRequests: true);
        if (!verification.Sound)
        {
            return new Reading(verification, [], await InScopeAsync(rows, scope), new HashSet<string?>());
        }

        var known = rows.Select(r => r.EventId).ToHashSet(StringComparer.Ordinal);
        if (entries.Values.SelectMany(x => x).Any(e => !known.Contains(e.Payload.GetValueOrDefault("eventId") as string)))
        {
            rows = await RowsAsync(orders, cancellationToken); // an event may have been committed since the first look
        }

        var byEvent = rows.ToLookup(r => r.EventId!, StringComparer.Ordinal);
        var items = orders.SelectMany(o => entries.GetValueOrDefault(o.OrderNumber, []).Select(e => Compare(new Subject(o.OrderNumber, o, IsRequest: false), e, byEvent))).ToList();
        var orderOf = orders.Where(o => o.RecommendationId is not null).ToDictionary(o => RequestReference.KeyOf(o.RecommendationId!), StringComparer.Ordinal);
        foreach (var (key, events) in entries.Where(e => OrderEvidenceLedger.IsRequest(e.Key)))
        {
            foreach (var entry in events)
            {
                // The entry says whose it is, not the row: the ledger has just been verified, and it still says so when the row has been changed or removed.
                if (await scope.MayReadRequestAsync(entry.Payload.GetValueOrDefault("department") as string, entry.Payload.GetValueOrDefault("costCentre") as string))
                {
                    items.Add(Compare(new Subject(key, orderOf.GetValueOrDefault(key), IsRequest: true), entry, byEvent));
                }
            }
        }

        return new Reading(verification, items, await InScopeAsync(rows, scope), entries.Values.SelectMany(x => x).Select(e => e.Payload.GetValueOrDefault("eventId") as string).ToHashSet(StringComparer.Ordinal));
    }

    private static async Task<IReadOnlyList<AuditEvent>> InScopeAsync(IReadOnlyList<AuditEvent> rows, LedgerScope scope)
    {
        var visible = new List<AuditEvent>(rows.Count);
        foreach (var row in rows)
        {
            var about = row.OrderId is null ? RecommendationEvidence.SubjectOf(row) : null;
            if (row.OrderId is not null || await scope.MayReadRequestAsync(about?.Department, about?.CostCentreCode))
            {
                visible.Add(row);
            }
        }

        return visible;
    }

    /// <summary>The rows of these orders and of all requests: a row without an order that has an event id is one of a request.</summary>
    private async Task<List<AuditEvent>> RowsAsync(IReadOnlyList<Order> orders, CancellationToken cancellationToken)
    {
        var ids = orders.Select(o => o.Id).ToList();
        return await db.AuditEvents.AsNoTracking().Where(e => e.EventId != null && (e.OrderId == null || ids.Contains(e.OrderId.Value))).ToListAsync(cancellationToken);
    }

    private static Item Compare(Subject subject, OrderLedgerEntry entry, ILookup<string, AuditEvent> rowsByEvent)
    {
        var payload = entry.Payload;
        var rawEventId = payload.GetValueOrDefault("eventId") as string;
        var eventId = Guid.TryParseExact(rawEventId, "D", out _) ? rawEventId : null;
        var rawType = payload.GetValueOrDefault("eventType") as string;
        var type = KnownEventTypes.Contains(rawType ?? string.Empty) ? rawType! : "Unknown";
        var occurredAt = DateTimeOffset.TryParse(payload.GetValueOrDefault("occurredAt") as string, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var time) ? time : (DateTimeOffset?)null;
        var rows = eventId is null ? [] : rowsByEvent[eventId].ToList();
        // A type this version does not know is shown as "Unknown". It is no sign of a change: only the comparison with the stored event decides that.
        var state = eventId is null || occurredAt is null ? EvidenceStates.Altered
            : rows.Count == 0 ? EvidenceStates.Unconfirmed
            : rows.Count != 1 || rows[0].LedgerEntryId != entry.EntryId
                || !string.Equals(OrderJournal.HashOf(rows[0], subject.Key), payload.GetValueOrDefault("recordHash") as string, StringComparison.Ordinal) ? EvidenceStates.Altered
            : EvidenceStates.Verified;
        var confirmed = state == EvidenceStates.Verified ? rows[0] : null;
        return new Item(
            new LedgerEventView(entry.Sequence, entry.EntryId, eventId, subject.Order?.OrderNumber, type, confirmed is null ? occurredAt : OrderJournal.Utc(confirmed.OccurredAtUtc),
                state, confirmed?.Outcome, confirmed?.ReasonCode, subject.Order?.Id, confirmed is null ? null : ActorOf(confirmed), confirmed?.DecisionId, subject.RequestId),
            entry, rows.Count == 1 ? rows[0] : null, subject);
    }

    private static string ActorOf(AuditEvent e) => e.ActorType == ActorType.Human ? e.ActorRole ?? nameof(ActorType.Human) : SystemActor;

    /// <summary>The page shows the beginning of the reference of a request, so the beginning finds it, if it is long enough to mean one request.</summary>
    private static bool IsReferenceOf(string? wanted, string? requestId) =>
        wanted?.Length >= OrderEvidenceLedger.RequestPrefix.Length + 8 && requestId?.StartsWith(wanted, StringComparison.OrdinalIgnoreCase) == true;

    private static bool Matches(LedgerEventView v, LedgerEventFilter f)
    {
        static bool Same(string? wanted, string? value) => wanted is null || string.Equals(wanted, value, StringComparison.OrdinalIgnoreCase);
        return (Same(f.OrderNumber, v.OrderNumber) || IsReferenceOf(f.OrderNumber, v.RequestId)) && Same(f.EventType, v.EventType) && Same(f.Actor, v.Actor) && Same(f.Outcome, v.Outcome) && Same(f.Evidence, v.EvidenceState)
            && (f.From is null || v.OccurredAtUtc >= f.From) && (f.To is null || v.OccurredAtUtc < f.To);
    }

    private static LedgerSummaryView Summarise(Reading reading, IReadOnlyList<Order> orders)
    {
        var sound = reading.Verification.Sound;
        var missing = reading.Rows.Where(r => !sound || !reading.Recorded.Contains(r.EventId)).OrderByDescending(r => r.Id).ToList();
        var numbers = orders.ToDictionary(o => o.Id, o => o.OrderNumber);
        int? Count(string state) => sound ? reading.Items.Count(i => i.View.EvidenceState == state) : null;
        List<string> Distinct(Func<LedgerEventView, string?> value) => reading.Items.Select(i => value(i.View)).OfType<string>().Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToList();
        return new LedgerSummaryView(
            sound ? reading.Items.Count : null, Count(EvidenceStates.Verified), Count(EvidenceStates.Altered), Count(EvidenceStates.Unconfirmed), missing.Count,
            reading.Rows.Select(r => r.OrderId).Concat(reading.Items.Select(i => i.View.OrderId)).OfType<int>().Distinct().Count(),
            missing.Take(MaxUnavailableListed).Select(r => new UnavailableEventView(r.OrderId is { } id ? numbers[id] : null, r.EventType, OrderJournal.Utc(r.OccurredAtUtc),
                r.OrderId is null ? RecommendationEvidence.SubjectOf(r)?.RequestId : null)).ToList(),
            Distinct(v => v.EventType), Distinct(v => v.Outcome), Distinct(v => v.Actor));
    }

    /// <summary>Which facts of the row differ from what the ledger entry says. The text of a row is only in the ledger as part of its hash.</summary>
    private static List<string> Differences(AuditEvent row, OrderLedgerEntry entry)
    {
        var p = entry.Payload;
        var different = new List<string>();
        void Check(string name, string key, string? value)
        {
            if (!string.Equals(p.GetValueOrDefault(key) as string, value, StringComparison.Ordinal))
            {
                different.Add(name);
            }
        }

        Check("event type", "eventType", row.EventType);
        Check("outcome", "outcome", row.Outcome);
        Check("reason", "reasonCode", row.ReasonCode);
        Check("actor", "actorId", row.ActorId);
        Check("actor role", "actorRole", row.ActorRole);
        Check("time", "occurredAt", AuditLedger.Format.Times.Text(OrderJournal.Utc(row.OccurredAtUtc)));
        Check("order content", "snapshotHash", row.SnapshotHash);
        Check("governance decision", "decisionId", row.DecisionId);
        Check("request", "correlationId", row.CorrelationId);
        if (row.LedgerEntryId != entry.EntryId)
        {
            different.Add("ledger entry id");
        }

        return different.Count > 0 ? different : ["summary, details, category or actor type"];
    }

    /// <summary>The server's signature over a human decision, for the event that records it.</summary>
    private async Task<SignatureView?> DecisionSignatureAsync(Order? order, LedgerEventView view, AuditEvent? row, CancellationToken cancellationToken)
    {
        if (order is null || view.EventType is not (OrderEventTypes.Approved or OrderEventTypes.Rejected))
        {
            return null;
        }

        var wanted = view.EventType == OrderEventTypes.Approved ? ApprovalDecision.Approved : ApprovalDecision.Rejected;
        var records = row is null ? [] : await db.ApprovalRecords.AsNoTracking()
            .Where(a => a.OrderId == order.Id && a.Decision == wanted && a.ApproverUserId == row.ActorId && a.OrderVersion == row.OrderVersion).ToListAsync(cancellationToken);
        var state = records.Count != 1 ? EvidenceStates.Unavailable : ApprovalSignature.Matches(records[0], order, signer) ? EvidenceStates.Verified : EvidenceStates.Altered;
        return new SignatureView(state, records.Count == 1 ? records[0].SigningKeyId : null, SignatureAlgorithm,
            "the decision, the order and its content hash, the approver and the approver's authority, the governance decision, the reason and the time");
    }

    private async Task<LedgerEventGovernanceView?> GovernanceAsync(Reading reading, LedgerEventView view, CancellationToken cancellationToken)
    {
        if (view.GovernanceDecisionId is not { } decisionId)
        {
            return null;
        }

        GovernanceDecisionRecord? record = null;
        string registered;
        try
        {
            record = await register.FindAsync(decisionId, cancellationToken);
            registered = record is null ? EvidenceStates.Missing : "Recorded";
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning("The governance register could not be read ({ErrorType}).", ex.GetType().Name);
            registered = EvidenceStates.Unavailable;
        }

        // The conditions are in the row of the evaluation. They are shown only if that row still matches its ledger entry.
        var source = reading.Items.FirstOrDefault(i => (OrderEventTypes.IsGovernanceResult(i.View.EventType) || i.View.EventType == OrderEventTypes.DuplicateBlocked) && i.Row?.DecisionId == decisionId);
        var sourceState = source?.View.EvidenceState ?? EvidenceStates.Unavailable;
        var result = sourceState == EvidenceStates.Verified ? OrderQueries.ResultOf(source!.Row!) : null;
        return new LedgerEventGovernanceView(
            decisionId, registered, record?.GovernanceOutcome ?? result?.Outcome,
            record?.GovernanceOutcome is { } stored && result is { Outcome: "Allowed" or "Denied" or "TerminalState" } ? stored == result.Outcome : null,
            record?.SpecificationName, record?.SpecificationVersion, record?.PolicyConfigurationHash, record?.EvaluatedAt, record?.LatestPersistenceStatus.ToString(),
            result?.Stage ?? string.Empty, sourceState, result?.Conditions ?? []);
    }

    internal static string StateOf(OrderLedgerVerification verification) => verification.Sound ? EvidenceStates.Verified : verification.Problem switch
    {
        OrderLedgerCodes.Invalid or OrderLedgerCodes.Truncated or OrderLedgerCodes.UnexpectedEntries or OrderLedgerCodes.CheckpointInvalid => EvidenceStates.Altered,
        _ => EvidenceStates.Unavailable,
    };

    private static readonly HashSet<string> KnownEventTypes = typeof(OrderEventTypes).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
        .Where(field => field.FieldType == typeof(string))
        .Select(field => (string)field.GetValue(null)!)
        .ToHashSet(StringComparer.Ordinal);
}
