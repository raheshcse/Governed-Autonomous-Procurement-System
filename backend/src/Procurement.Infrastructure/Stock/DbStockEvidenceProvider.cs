using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Stock;

/// <summary>
/// The database-backed implementation of the Governance-owned <see cref="IStockEvidenceProvider"/> (Phase 6.4).
///
/// It is READ-ONLY and only reports facts. It does not work out available stock or Gamma: it returns the on-hand and reserved
/// quantities, and Governance (PRE-02) calculates Available = OnHand - Reserved and the Gamma. Nothing is calculated twice.
///
/// Where the facts come from
///  - On-hand stock is the existing <see cref="Product.StockQuantity"/>. A product belongs to exactly ONE supplier, so that value IS the
///    supplier's stock; stock of different suppliers is never combined (different suppliers have different product rows).
///  - Reserved stock is the sum of <see cref="StockReservation"/> rows that are Active and not yet expired, but ONLY when a
///    <see cref="StockReservationCheckpoint"/> confirms the reservation list is complete.
///
/// How it fails closed (the interface can only return evidence or null, so "null" means "no reliable evidence"):
///  - Product missing, inactive, or owned by a DIFFERENT supplier than the one asked about: both methods return null.
///    (Stock or reservations of another supplier are never used.)
///  - Product does not track stock (service / made to order): on-hand is returned with TracksStock = false and no quantity;
///    reservations return null. Governance reports "availability unknown".
///  - Product unit of measure blank: on-hand quantity is returned as null (unknown), reserved is unknown too.
///  - Reservations cannot be trusted: evidence is returned with <c>ReservedQuantity = null</c> ("unknown", never zero). This happens when
///    there is no checkpoint, the checkpoint is dated in the future, or a row that could matter is unusable: unrecognised status, created
///    in the future, expiry before creation, quantity below 1, a different supplier, a different or blank unit of measure, a blank reference,
///    or the total overflows.
///  - A checkpoint only confirms the list as it was at <c>VerifiedAtUtc</c>. If any reservation row (any status) was created or changed AFTER
///    that time, the list is no longer the one that was confirmed, so the total is unknown (Phase 6.4 review). Equal times are accepted.
///  - A confirmed list with nothing counted is a VERIFIED ZERO: <c>ReservedQuantity = 0</c>. That is different from "unknown".
///  - A database failure is NOT hidden: the exception propagates and the evidence collector records "provider failed (ExceptionType)".
///    Cancellation propagates too.
///
/// Unit of measure: both evidence records carry the product's unit, so Governance can refuse to compare quantities counted in different
/// units (no conversion is ever invented). The unit is only reported when it is not blank.
///
/// <c>ObservedAt</c> is the time the database was READ (the Governance clock), NOT a time at which stock was physically counted or verified.
/// The product row has no "stock verified at" column. The 5-minute freshness rule therefore proves "just read", not "just counted".
///
/// Reservation semantics: only Active reservations reduce stock. Released and Cancelled never do. An Active reservation whose expiry is at or
/// before "now" (<see cref="IGovernanceClock"/>) is expired and does not reduce stock either.
///
/// One call reads the product, the checkpoint and the reservations inside one transaction, so a call never mixes database states.
/// (The two interface methods are separate calls; each is self-consistent, see the README for the remaining limitation.)
/// </summary>
public sealed class DbStockEvidenceProvider : IStockEvidenceProvider
{
    private readonly ProcurementDbContext _db;
    private readonly IGovernanceClock _clock;

    /// <summary>Creates the provider over the existing application database context.</summary>
    public DbStockEvidenceProvider(ProcurementDbContext db, IGovernanceClock clock)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(clock);
        _db = db;
        _clock = clock;
    }

    /// <inheritdoc />
    public async Task<StockOnHandEvidence?> GetOnHandAsync(int supplierId, int productId, CancellationToken cancellationToken)
    {
        var snapshot = await ReadAsync(supplierId, productId, includeReservations: false, cancellationToken).ConfigureAwait(false);
        return snapshot?.OnHand;
    }

    /// <inheritdoc />
    public async Task<StockReservationEvidence?> GetReservationsAsync(int supplierId, int productId, CancellationToken cancellationToken)
    {
        var snapshot = await ReadAsync(supplierId, productId, includeReservations: true, cancellationToken).ConfigureAwait(false);
        return snapshot?.Reservations;
    }

    private sealed record Snapshot(StockOnHandEvidence OnHand, StockReservationEvidence? Reservations);

    private sealed record ProductFacts(int Id, int SupplierId, bool IsActive, bool TracksStock, int StockQuantity, string UnitOfMeasure, DateTime UpdatedAtUtc);

    /// <summary>One reservation row read as plain data. Status stays TEXT so an unrecognised value can be reported instead of crashing.</summary>
    internal sealed class ReservationRow
    {
        public int Id { get; set; }
        public int SupplierId { get; set; }
        public string Reference { get; set; } = string.Empty;
        public long Quantity { get; set; }
        public string UnitOfMeasure { get; set; } = string.Empty;
        public string Status { get; set; } = string.Empty;
        public DateTime? ExpiresAtUtc { get; set; }
        public DateTime CreatedAtUtc { get; set; }
        public DateTime UpdatedAtUtc { get; set; }
    }

    private async Task<Snapshot?> ReadAsync(int supplierId, int productId, bool includeReservations, CancellationToken cancellationToken)
    {
        // One transaction (unless the caller already has one): everything below comes from the same database state.
        var ownsTransaction = _db.Database.CurrentTransaction is null;
        var transaction = ownsTransaction
            ? await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            var product = await _db.Products
                .AsNoTracking()
                .Where(p => p.Id == productId)
                .Select(p => new ProductFacts(p.Id, p.SupplierId, p.IsActive, p.TracksStock, p.StockQuantity, p.UnitOfMeasure, p.UpdatedAtUtc))
                .SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            // Missing, inactive, or another supplier's product: no reliable evidence for THIS supplier and product.
            if (product is null || !product.IsActive || product.SupplierId != supplierId)
            {
                return null;
            }

            var now = _clock.UtcNow;
            var unitValid = !string.IsNullOrWhiteSpace(product.UnitOfMeasure);
            var onHand = BuildOnHand(product, unitValid, now);

            if (!includeReservations)
            {
                return new Snapshot(onHand, null);
            }

            if (!product.TracksStock)
            {
                return new Snapshot(onHand, null);
            }

            var checkpoint = await _db.StockReservationCheckpoints
                .AsNoTracking()
                .Where(c => c.ProductId == productId)
                .Select(c => new { c.VerifiedAtUtc })
                .SingleOrDefaultAsync(cancellationToken)
                .ConfigureAwait(false);

            var rows = await _db.Database
                .SqlQuery<ReservationRow>($"SELECT \"Id\", \"SupplierId\", \"Reference\", \"Quantity\", \"UnitOfMeasure\", \"Status\", \"ExpiresAtUtc\", \"CreatedAtUtc\", \"UpdatedAtUtc\" FROM \"StockReservations\" WHERE \"ProductId\" = {productId} ORDER BY \"Id\"")
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            var reserved = SumActive(product, unitValid, checkpoint?.VerifiedAtUtc, rows, now, out var tally);
            var state = reserved is null ? "unknown" : "verified";
            var reason = tally.Problem is null ? string.Empty : $";reason={tally.Problem}";

            var reservationEvidence = new StockReservationEvidence(
                new EvidenceMetadata(
                    $"sqlite:StockReservations/product={Num(productId)};supplier={Num(supplierId)};state={state};active={Num(tally.Active)};expired={Num(tally.Expired)};released={Num(tally.Released)};cancelled={Num(tally.Cancelled)}{reason}",
                    now),
                supplierId,
                productId,
                reserved,
                unitValid ? product.UnitOfMeasure.Trim() : null);

            return new Snapshot(onHand, reservationEvidence);
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static StockOnHandEvidence BuildOnHand(ProductFacts product, bool unitValid, DateTimeOffset now)
    {
        var source = $"sqlite:Products/{Num(product.Id)};supplier={Num(product.SupplierId)};unit={product.UnitOfMeasure};rowUpdated={ToUtc(product.UpdatedAtUtc):O}";

        // No tracked stock level, or an unusable unit: the quantity is reported as unknown (null), never as zero.
        long? quantity = product.TracksStock && unitValid ? product.StockQuantity : null;
        if (product.TracksStock && !unitValid)
        {
            source += ";state=unknown;reason=unit of measure is blank";
        }

        return new StockOnHandEvidence(new EvidenceMetadata(source, now), product.SupplierId, product.Id, product.TracksStock, quantity, unitValid ? product.UnitOfMeasure.Trim() : null);
    }

    private sealed class Tally
    {
        public int Active;
        public int Expired;
        public int Released;
        public int Cancelled;
        public string? Problem;
    }

    /// <summary>The total of Active, unexpired reservations, or null when it cannot be trusted. Never returns a guess.</summary>
    private static long? SumActive(ProductFacts product, bool unitValid, DateTime? checkpointVerifiedAtUtc, List<ReservationRow> rows, DateTimeOffset now, out Tally tally)
    {
        tally = new Tally();

        if (checkpointVerifiedAtUtc is not { } verified)
        {
            tally.Problem = "reservation list was never confirmed complete (no checkpoint)";
            return null;
        }

        if (ToUtc(verified) > now)
        {
            tally.Problem = "checkpoint is dated in the future";
            return null;
        }

        if (!unitValid)
        {
            tally.Problem = "product unit of measure is blank";
            return null;
        }

        var verifiedUtc = ToUtc(verified);
        long total = 0;
        var changedAfterCheckpoint = false;
        foreach (var row in rows)
        {
            if (ToUtc(row.CreatedAtUtc) > verifiedUtc || ToUtc(row.UpdatedAtUtc) > verifiedUtc)
            {
                changedAfterCheckpoint = true;
            }

            if (!TryParseStatus(row.Status, out var status))
            {
                tally.Problem ??= $"reservation {row.Id.ToString(CultureInfo.InvariantCulture)} has an unrecognised status";
                continue;
            }

            if (status == StockReservationStatus.Released)
            {
                tally.Released++;
                continue;
            }

            if (status == StockReservationStatus.Cancelled)
            {
                tally.Cancelled++;
                continue;
            }

            // Active from here on.
            var created = ToUtc(row.CreatedAtUtc);
            if (created > now)
            {
                tally.Problem ??= $"reservation {row.Id.ToString(CultureInfo.InvariantCulture)} was created in the future";
                continue;
            }

            if (row.ExpiresAtUtc is { } expiresRaw)
            {
                var expires = ToUtc(expiresRaw);
                if (expires < created)
                {
                    tally.Problem ??= $"reservation {row.Id.ToString(CultureInfo.InvariantCulture)} expires before it was created";
                    continue;
                }

                if (expires <= now)
                {
                    // Reliably expired: it no longer holds stock.
                    tally.Expired++;
                    continue;
                }
            }

            if (row.SupplierId != product.SupplierId)
            {
                tally.Problem ??= $"reservation {row.Id.ToString(CultureInfo.InvariantCulture)} belongs to a different supplier than the product";
                continue;
            }

            if (string.IsNullOrWhiteSpace(row.Reference))
            {
                tally.Problem ??= $"reservation {row.Id.ToString(CultureInfo.InvariantCulture)} has no reference";
                continue;
            }

            if (!string.Equals(row.UnitOfMeasure, product.UnitOfMeasure, StringComparison.Ordinal))
            {
                tally.Problem ??= $"reservation {row.Id.ToString(CultureInfo.InvariantCulture)} is in a different unit of measure than the product";
                continue;
            }

            if (row.Quantity < 1)
            {
                tally.Problem ??= $"reservation {row.Id.ToString(CultureInfo.InvariantCulture)} has an invalid quantity";
                continue;
            }

            try
            {
                total = checked(total + row.Quantity);
            }
            catch (OverflowException)
            {
                tally.Problem ??= "the reserved total is too large to add exactly";
                continue;
            }

            tally.Active++;
        }

        if (tally.Problem is null && changedAfterCheckpoint)
        {
            tally.Problem = "a reservation was created or changed after the checkpoint was recorded";
        }

        return tally.Problem is null ? total : null;
    }

    /// <summary>Exact name match only, so "1" or "active" (wrong case) are NOT silently accepted.</summary>
    private static bool TryParseStatus(string? text, out StockReservationStatus status)
    {
        status = default;
        foreach (var candidate in Enum.GetValues<StockReservationStatus>())
        {
            if (string.Equals(text, candidate.ToString(), StringComparison.Ordinal))
            {
                status = candidate;
                return true;
            }
        }

        return false;
    }

    /// <summary>The database stores UTC times as text without a time zone; they are always UTC in this system.</summary>
    private static DateTimeOffset ToUtc(DateTime value) => new(DateTime.SpecifyKind(value, DateTimeKind.Utc));

    private static string Num(int value) => value.ToString(CultureInfo.InvariantCulture);
}
