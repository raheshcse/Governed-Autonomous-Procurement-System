namespace Procurement.Core.Domain.Entities;

/// <summary>
/// Says "the list of reservations for this product was checked and is complete" (at <see cref="VerifiedAtUtc"/>, by
/// <see cref="Source"/>). Without a checkpoint nobody can tell "no reservations" from "reservations not recorded", so the evidence
/// provider reports the reserved quantity as UNKNOWN (not zero). With a checkpoint and no counted reservations it is a verified zero.
/// At most one checkpoint per product.
/// </summary>
public class StockReservationCheckpoint
{
    public int Id { get; set; }

    public int ProductId { get; set; }
    public Product Product { get; set; } = null!;

    public DateTime VerifiedAtUtc { get; set; }

    /// <summary>Who or what confirmed completeness (for example "SIMULATED demonstration inventory").</summary>
    public string Source { get; set; } = string.Empty;

    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
