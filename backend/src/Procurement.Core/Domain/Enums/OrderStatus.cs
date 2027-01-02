namespace Procurement.Core.Domain.Enums;

/// <summary>Where an order is in its life. The rules for moving between statuses come in later phases.</summary>
public enum OrderStatus
{
    Draft,
    PendingApproval,
    Approved,
    Rejected,
    /// <summary>Executed in SIMULATION only. No real purchase is ever made.</summary>
    Executed,
    Cancelled,
    /// <summary>Stopped by governance; only a human-authorised action can release it.</summary>
    Frozen,

    // Phases 11 and 12. Added at the end; the column stores the name, not the number.

    Submitted,

    /// <summary>The governance evaluation has not finished. Never treated as cleared.</summary>
    GovernancePending,

    GovernanceDenied,

    /// <summary>Every condition for the simulated execution was checked and the authorisation recorded.</summary>
    ExecutionPending,

    Executing,
    ExecutionFailed,
}
