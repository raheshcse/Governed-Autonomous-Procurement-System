using Procurement.Governance.Models;

namespace Procurement.Governance.Providers;

/// <summary>
/// Supplies supplier-specific stock evidence for PRE-02. Implemented later (Phase 6.4). Until a provider exists the collector
/// reports the evidence as unavailable and PRE-02 fails closed. Missing reservation evidence is never treated as zero reservations.
/// </summary>
public interface IStockEvidenceProvider
{
    /// <summary>The on-hand stock of one supplier for one product.</summary>
    Task<StockOnHandEvidence?> GetOnHandAsync(int supplierId, int productId, CancellationToken cancellationToken);

    /// <summary>The quantity of that supplier's stock already reserved for that product.</summary>
    Task<StockReservationEvidence?> GetReservationsAsync(int supplierId, int productId, CancellationToken cancellationToken);
}
