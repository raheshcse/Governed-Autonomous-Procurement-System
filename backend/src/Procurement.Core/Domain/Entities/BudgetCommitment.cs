using Procurement.Core.Domain.Enums;

namespace Procurement.Core.Domain.Entities;

/// <summary>A recorded commitment against a budget allocation (for example the value of an approved purchase order).</summary>
public class BudgetCommitment
{
    public int Id { get; set; }

    /// <summary>The allocation this commitment reduces. Every commitment is traceable to exactly one allocation.</summary>
    public int AllocationId { get; set; }
    public BudgetAllocation Allocation { get; set; } = null!;

    /// <summary>A human-readable reference, unique within the allocation, for example "PO-000123".</summary>
    public string Reference { get; set; } = string.Empty;

    /// <summary>The committed amount in whole cents.</summary>
    public long AmountCents { get; set; }

    /// <summary>The currency code. It must equal the allocation's currency or the commitment evidence is treated as unreliable.</summary>
    public string Currency { get; set; } = Domain.Currency.Code;

    public BudgetCommitmentStatus Status { get; set; } = BudgetCommitmentStatus.Committed;

    /// <summary>The order this commitment comes from, if any. Optional traceability only; nothing in Phase 6.3 sets or reads it.</summary>
    public int? OrderId { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
