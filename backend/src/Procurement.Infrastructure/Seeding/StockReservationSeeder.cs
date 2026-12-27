using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Seeding;

/// <summary>How many NEW rows a stock reservation seeding run added. Zeros mean the data was already there (or the products are absent).</summary>
public sealed record StockSeedResult(int CheckpointsAdded, int ReservationsAdded, int ProductsNotFound)
{
    public int TotalAdded => CheckpointsAdded + ReservationsAdded;
}

/// <summary>
/// Adds SIMULATED demonstration reservations to products that already exist in the catalogue, safely, any number of times.
/// This is demonstration data only. It is not live supplier or warehouse inventory and nothing connects to any external system.
///
/// Rules (the same philosophy as <see cref="CatalogueSeeder"/> and <see cref="BudgetSeeder"/>):
///  - Products are found by their natural key (SKU). A SKU that does not exist is skipped (no product is ever created or edited here).
///  - A product is seeded ONLY if it has no reservation checkpoint AND no reservation rows at all. If either exists the product is left
///    completely alone, so edited, released or deleted reservations are never put back or changed.
///  - Stock quantities (<see cref="Product.StockQuantity"/>) are never changed.
///  - Everything happens in one transaction.
/// </summary>
public sealed class StockReservationSeeder
{
    /// <summary>Text stored on every seeded checkpoint so the data is always recognisable as simulated.</summary>
    public const string SimulatedSource = "SIMULATED demonstration inventory (not live supplier or warehouse data)";

    private readonly ProcurementDbContext _db;

    public StockReservationSeeder(ProcurementDbContext db) => _db = db;

    private sealed record SeedReservation(string Reference, long Quantity, StockReservationStatus Status, DateTime? ExpiresAtUtc = null, DateTime? CreatedAtUtc = null);

    private sealed record SeedProduct(string Sku, IReadOnlyList<SeedReservation> Reservations);

    private static readonly DateTime DemoCreated = new(2026, 4, 1, 0, 0, 0, DateTimeKind.Utc);

    /// <summary>
    /// Pacific Office Supplies A4 paper: 420 on hand, two active reservations (100 + 50) and one released (30 ignored) = 270 available.
    /// Budget Bulk Traders A4 carton: 50 on hand, 45 reserved = only 5 available (insufficient for most orders).
    /// Southern Industrial safety glasses: 150 on hand, one active (40), one cancelled (25, ignored), one expired active (20, ignored) = 110 available.
    /// Kiwi IT laptops: 12 on hand with a confirmed empty reservation list (verified zero).
    /// </summary>
    private static readonly IReadOnlyList<SeedProduct> DemoProducts = new[]
    {
        new SeedProduct("OFF-PAPER-A4-500", new[]
        {
            new SeedReservation("DEMO-RES-001", 100, StockReservationStatus.Active),
            new SeedReservation("DEMO-RES-002", 50, StockReservationStatus.Active),
            new SeedReservation("DEMO-RES-003", 30, StockReservationStatus.Released),
        }),
        new SeedProduct("OFF-PAPER-A4-CTN", new[]
        {
            new SeedReservation("DEMO-RES-004", 45, StockReservationStatus.Active),
        }),
        new SeedProduct("SAF-GLASSES-CLR", new[]
        {
            new SeedReservation("DEMO-RES-005", 40, StockReservationStatus.Active),
            new SeedReservation("DEMO-RES-006", 25, StockReservationStatus.Cancelled),
            new SeedReservation("DEMO-RES-007", 20, StockReservationStatus.Active, ExpiresAtUtc: new DateTime(2026, 2, 10, 0, 0, 0, DateTimeKind.Utc), CreatedAtUtc: new DateTime(2026, 1, 10, 0, 0, 0, DateTimeKind.Utc)),
        }),
        new SeedProduct("IT-LAPTOP-14", Array.Empty<SeedReservation>()),
    };

    public async Task<StockSeedResult> SeedAsync(CancellationToken cancellationToken = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var checkpoints = 0;
        var reservations = 0;
        var missing = 0;

        foreach (var demo in DemoProducts)
        {
            var product = await _db.Products.AsNoTracking()
                .Where(p => p.Sku == demo.Sku)
                .Select(p => new { p.Id, p.SupplierId, p.UnitOfMeasure })
                .SingleOrDefaultAsync(cancellationToken);
            if (product is null)
            {
                missing++;
                continue;
            }

            var alreadyHandled = await _db.StockReservationCheckpoints.AnyAsync(c => c.ProductId == product.Id, cancellationToken)
                || await _db.StockReservations.AnyAsync(r => r.ProductId == product.Id, cancellationToken);
            if (alreadyHandled)
            {
                continue;
            }

            _db.StockReservationCheckpoints.Add(new StockReservationCheckpoint
            {
                ProductId = product.Id,
                VerifiedAtUtc = now,
                Source = SimulatedSource,
                UpdatedAtUtc = now,
            });
            checkpoints++;

            foreach (var r in demo.Reservations)
            {
                _db.StockReservations.Add(new StockReservation
                {
                    ProductId = product.Id,
                    SupplierId = product.SupplierId,
                    Reference = r.Reference,
                    Quantity = r.Quantity,
                    UnitOfMeasure = product.UnitOfMeasure,
                    Status = r.Status,
                    ExpiresAtUtc = r.ExpiresAtUtc,
                    CreatedAtUtc = r.CreatedAtUtc ?? DemoCreated,
                    UpdatedAtUtc = now,
                });
                reservations++;
            }
        }

        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new StockSeedResult(checkpoints, reservations, missing);
    }
}
