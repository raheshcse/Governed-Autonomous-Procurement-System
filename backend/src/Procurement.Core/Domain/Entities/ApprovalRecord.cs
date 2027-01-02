using Procurement.Core.Domain.Enums;

namespace Procurement.Core.Domain.Entities;

/// <summary>One approval or rejection decision, tied to the exact order version and contents it was given for.</summary>
public class ApprovalRecord
{
    public int Id { get; set; }

    public int OrderId { get; set; }
    public Order Order { get; set; } = null!;

    /// <summary>The order version this decision applies to.</summary>
    public int OrderVersion { get; set; }

    /// <summary>The order's content hash at that version.</summary>
    public string ContentHash { get; set; } = string.Empty;

    /// <summary>Which level of the approval chain this decision satisfies (1 = lowest).</summary>
    public int Level { get; set; }

    /// <summary>Only for rows made with the old demonstration roles. A real decision names an account instead.</summary>
    public int? DemoRoleId { get; set; }
    public DemoRole? DemoRole { get; set; }

    // ---- Phase 11: who decided, with what authority, and a signature over exactly that. ----

    /// <summary>The signed-in account that decided. Taken from the session, never from the request body.</summary>
    public string? ApproverUserId { get; set; }

    public string? ApproverRole { get; set; }

    /// <summary>The scope entry that gave the authority, as it was at the time of the decision.</summary>
    public string? AuthorityDepartment { get; set; }

    public string? AuthorityCostCentre { get; set; }
    public long? AuthorityLimitCents { get; set; }

    /// <summary>The governance evaluation made at the time of this decision.</summary>
    public string? GovernanceDecisionId { get; set; }

    /// <summary>The exact canonical text that was signed.</summary>
    public string? SignedPayload { get; set; }

    /// <summary>Base64 ECDSA P-256 signature of <see cref="SignedPayload"/> by the server's order key.</summary>
    public string? Signature { get; set; }

    public string? SigningKeyId { get; set; }

    public ApprovalDecision Decision { get; set; }
    public string? Comment { get; set; }
    public DateTime DecidedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>True once the order has changed and this decision no longer counts. The record is kept as history.</summary>
    public bool IsSuperseded { get; set; }

    /// <summary>Id of the matching governance ledger entry, once the ledger exists (later phase).</summary>
    public string? LedgerEntryId { get; set; }
}
