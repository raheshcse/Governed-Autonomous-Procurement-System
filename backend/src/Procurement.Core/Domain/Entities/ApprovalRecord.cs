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

    public int DemoRoleId { get; set; }
    public DemoRole DemoRole { get; set; } = null!;

    public ApprovalDecision Decision { get; set; }
    public string? Comment { get; set; }
    public DateTime DecidedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>True once the order has changed and this decision no longer counts. The record is kept as history.</summary>
    public bool IsSuperseded { get; set; }

    /// <summary>Id of the matching governance ledger entry, once the ledger exists (later phase).</summary>
    public string? LedgerEntryId { get; set; }
}
