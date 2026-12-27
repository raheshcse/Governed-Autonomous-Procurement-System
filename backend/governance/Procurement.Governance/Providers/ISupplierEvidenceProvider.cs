using Procurement.Governance.Models;

namespace Procurement.Governance.Providers;

/// <summary>
/// Supplies authoritative supplier facts for INV-01. Governance never trusts supplier information that came only from the AI model.
/// Implemented outside Governance (Infrastructure). Return null when the evidence cannot be obtained; governance then fails closed.
/// </summary>
public interface ISupplierEvidenceProvider
{
    /// <summary>Reads the supplier's compliance status and whether the product really belongs to that supplier.</summary>
    Task<SupplierEligibilityEvidence?> GetSupplierEvidenceAsync(int supplierId, int productId, CancellationToken cancellationToken);
}
