namespace Procurement.Core.Domain.Enums;

/// <summary>
/// The life of a stock reservation. Only <see cref="Active"/> (and not yet expired) reservations reduce the available stock.
/// Stored as text. A stored value that is not one of these names is treated as unreliable evidence, never as harmless.
/// </summary>
public enum StockReservationStatus
{
    /// <summary>Stock is held. Reduces available stock until it is released, cancelled or expires.</summary>
    Active,

    /// <summary>The hold ended normally (for example the goods were taken). Does not reduce available stock.</summary>
    Released,

    /// <summary>The hold was cancelled. Does not reduce available stock.</summary>
    Cancelled,
}
