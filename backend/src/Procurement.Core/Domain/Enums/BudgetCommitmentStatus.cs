namespace Procurement.Core.Domain.Enums;

/// <summary>
/// Whether a recorded commitment currently uses up part of a budget allocation.
///
/// Only <see cref="Committed"/> reduces the available budget. A commitment that has been <see cref="Released"/> (the money is
/// free again, for example after an order was rejected or reduced) or <see cref="Cancelled"/> does not. Any other value is not
/// understood, and budget evidence built on it is treated as unreliable rather than guessed at.
///
/// This is NOT derived from <see cref="OrderStatus"/> by any code in Phase 6.3: nothing creates commitments yet. The intended
/// relationship, for the later phase that records them, is documented in the Governance README ("Commitment status mapping").
/// </summary>
public enum BudgetCommitmentStatus
{
    /// <summary>The amount is formally committed and reduces the available budget.</summary>
    Committed,

    /// <summary>The amount was committed and has since been released. It no longer reduces the available budget.</summary>
    Released,

    /// <summary>The commitment was cancelled. It does not reduce the available budget.</summary>
    Cancelled,
}
