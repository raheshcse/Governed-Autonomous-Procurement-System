namespace Procurement.Core.Domain.Entities;

/// <summary>
/// An organisational budget allocated to one department and cost centre for a period. This is the authoritative "how much money
/// was set aside" record that governance reads. It is NOT the budget a user mentions in a chat request.
/// </summary>
public class BudgetAllocation
{
    public int Id { get; set; }

    /// <summary>The department the budget belongs to, for example "Manufacturing". Informational: matching is done on the cost centre.</summary>
    public string Department { get; set; } = string.Empty;

    /// <summary>The cost-centre code, for example "MFG-001". Matched case-insensitively.</summary>
    public string CostCentreCode { get; set; } = string.Empty;

    /// <summary>The allocated amount in whole cents. Never a floating-point value.</summary>
    public long AllocatedCents { get; set; }

    /// <summary>The currency code. Version 1 supports only <see cref="Currency.Code"/>; anything else is reported, never converted.</summary>
    public string Currency { get; set; } = Domain.Currency.Code;

    /// <summary>First day (inclusive) the allocation can be used.</summary>
    public DateOnly PeriodStart { get; set; }

    /// <summary>Last day (inclusive) the allocation can be used.</summary>
    public DateOnly PeriodEnd { get; set; }

    /// <summary>False means the allocation is withdrawn and must not be used.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>
    /// When the list of commitments for this allocation was last confirmed complete (reconciled). Null means it has never been
    /// confirmed: "no commitments are recorded" then does NOT mean "no money is committed", so commitment evidence is unknown, not zero.
    /// </summary>
    public DateTime? CommitmentsVerifiedAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<BudgetCommitment> Commitments { get; set; } = new();
}
