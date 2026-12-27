using Procurement.Core.Domain.Enums;

namespace Procurement.Core.Domain.Entities;

/// <summary>
/// A hold on some of one product's stock. The product belongs to exactly one supplier, so every reservation is supplier-specific:
/// <see cref="SupplierId"/> must equal the product's supplier (the evidence provider treats any difference as unreliable evidence).
/// Quantities are whole numbers of the product's unit of measure.
/// </summary>
public class StockReservation
{
    public int Id { get; set; }

    public int ProductId { get; set; }
    public Product Product { get; set; } = null!;

    /// <summary>The supplier whose stock is held. Stored so that an inconsistent product/supplier link can be detected.</summary>
    public int SupplierId { get; set; }

    /// <summary>Human-readable reference, unique within the product (for example "RES-2026-0042").</summary>
    public string Reference { get; set; } = string.Empty;

    /// <summary>Held quantity, at least 1, in <see cref="UnitOfMeasure"/>.</summary>
    public long Quantity { get; set; }

    /// <summary>Must equal the product's unit of measure. Quantities in different units are never subtracted.</summary>
    public string UnitOfMeasure { get; set; } = "each";

    public StockReservationStatus Status { get; set; } = StockReservationStatus.Active;

    /// <summary>Optional. An Active reservation whose expiry is at or before "now" no longer reduces available stock.</summary>
    public DateTime? ExpiresAtUtc { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
