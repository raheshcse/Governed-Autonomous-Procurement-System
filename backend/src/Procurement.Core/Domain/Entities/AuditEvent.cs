using Procurement.Core.Domain.Enums;

namespace Procurement.Core.Domain.Entities;

/// <summary>One entry in the audit trail: who did what, when, and to which order.</summary>
public class AuditEvent
{
    public int Id { get; set; }
    public DateTime OccurredAtUtc { get; set; } = DateTime.UtcNow;

    public ActorType ActorType { get; set; }

    /// <summary>The demo role in use, if a human acted. Null for AI/system events.</summary>
    public string? ActorRole { get; set; }

    /// <summary>A short name such as "OrderSubmitted". Free text for now; later phases define the list.</summary>
    public string EventType { get; set; } = string.Empty;

    public int? OrderId { get; set; }
    public Order? Order { get; set; }
    public int? OrderVersion { get; set; }

    /// <summary>One-line, human-readable description.</summary>
    public string Summary { get; set; } = string.Empty;

    /// <summary>Optional extra detail as JSON.</summary>
    public string? DetailsJson { get; set; }

    /// <summary>Links this event to a governance decision (later phase).</summary>
    public string? DecisionId { get; set; }
    public string? LedgerEntryId { get; set; }

    // ---- Phase 12: identity, correlation and integrity of order events. Null for rows without them. ----

    public string? EventId { get; set; }

    /// <summary>The account (or system identity) that acted.</summary>
    public string? ActorId { get; set; }

    /// <summary>Ties together everything one request did.</summary>
    public string? CorrelationId { get; set; }

    /// <summary>Human action, governance decision, cryptographic verification, system operation or security incident.</summary>
    public string? Category { get; set; }

    public string? Outcome { get; set; }
    public string? ReasonCode { get; set; }
    public string? SnapshotHash { get; set; }
    public int? LedgerSequence { get; set; }
}
