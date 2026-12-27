using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Suppliers;

/// <summary>
/// The database-backed implementation of the Governance-owned <see cref="ISupplierEvidenceProvider"/> (Phase 6.5, INV-01).
///
/// It is READ-ONLY and only reports facts. It never decides eligibility: it returns the supplier's stored compliance status and the supplier that
/// actually supplies the product, and Governance (<c>SupplierEligibilityPolicy</c>) decides. A supplier record existing is NOT eligibility.
///
/// Authoritative source: <c>Suppliers.ComplianceStatus</c> (the only compliance field; no schema change was needed) and <c>Products.SupplierId</c>.
///
/// What each situation returns (the interface can only return evidence or null, so null means "no reliable evidence"):
///  - Supplier or product not found (unknown) or an id that is not positive: null.
///  - Supplier found, product found: evidence with the supplier's status exactly as stored, and the product's REAL supplier id. If the product belongs
///    to another supplier, the evidence says so and the policy reports the identity mismatch.
///  - A stored status that is not exactly one of the known names: the evidence carries a value outside the enum, which the policy reports as invalid evidence.
///  - Ineligible (Pending, Suspended, Blocked): returned as is; the policy denies. It is not hidden or turned into null.
///  - A database failure is NOT hidden: the exception propagates and the collector records "provider failed (ExceptionType)". Cancellation propagates too.
///
/// <c>ObservedAt</c> is the time the database was READ (the governance clock). The supplier row has no "status verified at" column, so freshness proves
/// "just read", not "recently reviewed".
///
/// One call reads the product and the supplier inside one transaction, so a call never mixes database states.
/// </summary>
public sealed class DbSupplierEvidenceProvider : ISupplierEvidenceProvider
{
    /// <summary>The value used when the stored status is not a known status name. It is outside <see cref="SupplierComplianceStatus"/> on purpose.</summary>
    internal const SupplierComplianceStatus UnrecognisedStatus = (SupplierComplianceStatus)(-1);

    private readonly ProcurementDbContext _db;
    private readonly IGovernanceClock _clock;

    /// <summary>Creates the provider over the existing application database context.</summary>
    public DbSupplierEvidenceProvider(ProcurementDbContext db, IGovernanceClock clock)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(clock);
        _db = db;
        _clock = clock;
    }

    /// <inheritdoc />
    public async Task<SupplierEligibilityEvidence?> GetSupplierEvidenceAsync(int supplierId, int productId, CancellationToken cancellationToken)
    {
        if (supplierId <= 0 || productId <= 0)
        {
            return null;
        }

        var ownsTransaction = _db.Database.CurrentTransaction is null;
        var transaction = ownsTransaction
            ? await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            var productSupplierId = await _db.Products
                .AsNoTracking()
                .Where(p => p.Id == productId)
                .Select(p => (int?)p.SupplierId)
                .SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            // The status is read as text so that an unrecognised stored value can be reported instead of crashing the read.
            var statusRows = await _db.Database
                .SqlQuery<string>($"SELECT \"ComplianceStatus\" AS \"Value\" FROM \"Suppliers\" WHERE \"Id\" = {supplierId}")
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            if (productSupplierId is null || statusRows.Count != 1)
            {
                return null;
            }

            var status = TryParseStatus(statusRows[0], out var parsed) ? parsed : UnrecognisedStatus;
            var source = string.Create(
                CultureInfo.InvariantCulture,
                $"sqlite:Suppliers/{supplierId};product={productId};productSupplier={productSupplierId.Value}");

            return new SupplierEligibilityEvidence(
                new EvidenceMetadata(source, _clock.UtcNow),
                supplierId,
                productId,
                productSupplierId.Value,
                status);
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    /// <summary>Exact name match only, so "1", "approved" (wrong case) or " Approved" are NOT silently accepted.</summary>
    private static bool TryParseStatus(string? text, out SupplierComplianceStatus status)
    {
        status = default;
        foreach (var candidate in Enum.GetValues<SupplierComplianceStatus>())
        {
            if (string.Equals(text, candidate.ToString(), StringComparison.Ordinal))
            {
                status = candidate;
                return true;
            }
        }

        return false;
    }
}
