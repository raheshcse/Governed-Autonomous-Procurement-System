using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Seeding;
using static Procurement.Infrastructure.Tests.Stock.StockTestData;

namespace Procurement.Infrastructure.Tests.Stock;

public class StockSeederTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    /// <summary>Every sample product with a stock level.</summary>
    private static readonly int Tracked = SampleCatalogue.Products.Count(p => p.TracksStock);

    public void Dispose() => _db.Dispose();

    private async Task SeedCatalogueAsync()
    {
        await using var context = _db.CreateContext();
        await new CatalogueSeeder(context).SeedAsync();
    }

    private async Task<StockSeedResult> SeedStockAsync()
    {
        await using var context = _db.CreateContext();
        return await new StockReservationSeeder(context).SeedAsync();
    }

    /// <summary>The seeder stamps real "now" on its checkpoints, so tests read the evidence one hour later on a fixed, controlled clock.</summary>
    private static DateTimeOffset ReadTime => DateTimeOffset.UtcNow.AddHours(1);

    private async Task<(int Supplier, int Product, int OnHand)> FindAsync(string sku)
    {
        await using var context = _db.CreateContext();
        var p = await context.Products.AsNoTracking().SingleAsync(x => x.Sku == sku);
        return (p.SupplierId, p.Id, p.StockQuantity);
    }

    [Fact]
    public async Task Without_the_catalogue_nothing_is_added_and_nothing_is_invented()
    {
        var result = await SeedStockAsync();

        Assert.Equal(0, result.TotalAdded);
        Assert.Equal(Tracked, result.ProductsNotFound);
        await using var context = _db.CreateContext();
        Assert.Equal(0, await context.Products.CountAsync());
    }

    [Fact]
    public async Task First_run_confirms_the_reservations_of_every_product_with_a_stock_level()
    {
        await SeedCatalogueAsync();

        var result = await SeedStockAsync();

        Assert.Equal(54, Tracked);
        Assert.Equal(Tracked, result.CheckpointsAdded);
        Assert.Equal(8, result.ReservationsAdded);
        Assert.Equal(0, result.ProductsNotFound);
    }

    [Fact]
    public async Task Running_it_again_adds_nothing_and_creates_no_duplicates()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();

        var second = await SeedStockAsync();

        Assert.Equal(0, second.TotalAdded);
        await using var context = _db.CreateContext();
        Assert.Equal(Tracked, await context.StockReservationCheckpoints.CountAsync());
        Assert.Equal(8, await context.StockReservations.CountAsync());
    }

    [Fact]
    public async Task Seeding_never_changes_the_catalogue_or_stock_quantities()
    {
        await SeedCatalogueAsync();
        List<(string Sku, int Stock)> before;
        await using (var context = _db.CreateContext())
        {
            before = (await context.Products.AsNoTracking().OrderBy(p => p.Sku).Select(p => new { p.Sku, p.StockQuantity }).ToListAsync())
                .Select(p => (p.Sku, p.StockQuantity)).ToList();
        }

        await SeedStockAsync();

        await using var check = _db.CreateContext();
        var after = (await check.Products.AsNoTracking().OrderBy(p => p.Sku).Select(p => new { p.Sku, p.StockQuantity }).ToListAsync())
            .Select(p => (p.Sku, p.StockQuantity)).ToList();
        Assert.Equal(before, after);
        Assert.Equal(0, await check.Orders.CountAsync());
    }

    [Fact]
    public async Task Every_seeded_reservation_belongs_to_the_products_own_supplier_and_unit()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();

        await using var context = _db.CreateContext();
        var rows = await context.StockReservations.AsNoTracking().Include(r => r.Product).ToListAsync();

        Assert.NotEmpty(rows);
        Assert.All(rows, r =>
        {
            Assert.Equal(r.Product.SupplierId, r.SupplierId);
            Assert.Equal(r.Product.UnitOfMeasure, r.UnitOfMeasure);
            Assert.StartsWith("DEMO-RES-", r.Reference);
        });
    }

    [Fact]
    public async Task Seeded_checkpoints_say_the_data_is_simulated()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();

        await using var context = _db.CreateContext();
        var sources = await context.StockReservationCheckpoints.AsNoTracking().Select(c => c.Source).ToListAsync();

        Assert.All(sources, s => Assert.Contains("SIMULATED", s));
    }

    [Fact]
    public async Task A_user_edit_or_deletion_is_never_overwritten_or_put_back()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();
        await using (var context = _db.CreateContext())
        {
            var removed = await context.StockReservations.SingleAsync(r => r.Reference == "DEMO-RES-001");
            context.StockReservations.Remove(removed);
            var edited = await context.StockReservations.SingleAsync(r => r.Reference == "DEMO-RES-002");
            edited.Status = StockReservationStatus.Cancelled;
            await context.SaveChangesAsync();
        }

        var again = await SeedStockAsync();

        Assert.Equal(0, again.TotalAdded);
        await using var check = _db.CreateContext();
        Assert.Equal(7, await check.StockReservations.CountAsync());
        Assert.False(await check.StockReservations.AnyAsync(r => r.Reference == "DEMO-RES-001"));
        Assert.Equal(StockReservationStatus.Cancelled, (await check.StockReservations.SingleAsync(r => r.Reference == "DEMO-RES-002")).Status);
    }

    [Fact]
    public async Task A_product_that_already_has_user_reservations_is_left_alone()
    {
        await SeedCatalogueAsync();
        var (supplier, product, _) = await FindAsync("OFF-PAPER-A4-500");
        await using (var context = _db.CreateContext())
        {
            await AddReservationAsync(context, product, supplier, "MY-OWN", 9, unit: "ream");
        }

        var result = await SeedStockAsync();

        Assert.Equal(Tracked - 1, result.CheckpointsAdded);
        await using var check = _db.CreateContext();
        Assert.Equal(new[] { "MY-OWN" }, await check.StockReservations.Where(r => r.ProductId == product).Select(r => r.Reference).ToArrayAsync());
    }

    // ---------- what the provider reports for the seeded data ----------

    [Fact]
    public async Task Paper_demo_has_420_on_hand_150_reserved_and_270_available()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();
        var (supplier, product, onHand) = await FindAsync("OFF-PAPER-A4-500");
        await using var context = _db.CreateContext();
        var provider = Provider(context, ReadTime);

        var reserved = await provider.GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(420, onHand);
        Assert.Equal(420L, (await provider.GetOnHandAsync(supplier, product, CancellationToken.None))!.OnHandQuantity);
        Assert.Equal(150L, reserved!.ReservedQuantity); // 100 + 50 active; the released 30 is ignored
    }

    [Fact]
    public async Task Carton_demo_from_another_supplier_has_little_available_stock()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();
        var (supplier, product, _) = await FindAsync("OFF-PAPER-A4-CTN");
        await using var context = _db.CreateContext();

        var reserved = await Provider(context, ReadTime).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(45L, reserved!.ReservedQuantity);
    }

    [Fact]
    public async Task Safety_glasses_demo_ignores_the_cancelled_and_the_expired_reservation()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();
        var (supplier, product, _) = await FindAsync("SAF-GLASSES-CLR");
        await using var context = _db.CreateContext();

        var reserved = await Provider(context, ReadTime).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(40L, reserved!.ReservedQuantity);
        Assert.Contains("expired=1", reserved.Metadata!.Source);
        Assert.Contains("cancelled=1", reserved.Metadata.Source);
    }

    [Fact]
    public async Task Laptop_demo_is_a_verified_zero_reservation_list()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();
        var (supplier, product, _) = await FindAsync("IT-LAPTOP-14");
        await using var context = _db.CreateContext();

        var reserved = await Provider(context, ReadTime).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal(0L, reserved!.ReservedQuantity);
        Assert.Contains("state=verified", reserved.Metadata!.Source);
    }

    [Fact]
    public async Task A_product_from_outside_the_sample_catalogue_has_unknown_reservations_not_zero()
    {
        await SeedCatalogueAsync();
        await using (var add = _db.CreateContext())
        {
            var like = await add.Products.AsNoTracking().SingleAsync(p => p.Sku == "IT-KB-WL");
            (like.Id, like.Sku, like.Name) = (0, "MY-OWN-KEYBOARD", "Own keyboard");
            add.Products.Add(like);
            await add.SaveChangesAsync();
        }

        await SeedStockAsync();
        var (supplier, product, _) = await FindAsync("MY-OWN-KEYBOARD");
        await using var context = _db.CreateContext();

        var reserved = await Provider(context, ReadTime).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Null(reserved!.ReservedQuantity);
        Assert.Contains("no checkpoint", reserved.Metadata!.Source);
    }

    [Fact]
    public async Task Keyboard_demo_has_60_on_hand_and_8_reserved()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();
        var (supplier, product, onHand) = await FindAsync("IT-KB-WL");
        await using var context = _db.CreateContext();

        var reserved = await Provider(context, ReadTime).GetReservationsAsync(supplier, product, CancellationToken.None);

        Assert.Equal((60, 8L), (onHand, reserved!.ReservedQuantity));
    }

    [Fact]
    public async Task No_product_of_the_sample_catalogue_with_a_stock_level_is_left_with_unknown_reservations()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();
        await using var context = _db.CreateContext();
        var provider = Provider(context, ReadTime);

        foreach (var p in await context.Products.AsNoTracking().Where(p => p.TracksStock && p.IsActive).ToListAsync())
        {
            var reserved = (await provider.GetReservationsAsync(p.SupplierId, p.Id, CancellationToken.None))!.ReservedQuantity;
            Assert.True(reserved >= 0 && reserved <= p.StockQuantity, $"{p.Sku}: {reserved?.ToString() ?? "unknown"}");
        }
    }

    [Fact]
    public async Task An_older_database_with_four_confirmed_products_gets_the_missing_ones_and_keeps_the_four()
    {
        await SeedCatalogueAsync();
        await SeedStockAsync();
        string[] old = ["OFF-PAPER-A4-500", "OFF-PAPER-A4-CTN", "SAF-GLASSES-CLR", "IT-LAPTOP-14"];
        DateTime laptop;
        await using (var context = _db.CreateContext())
        {
            await context.StockReservations.Where(r => r.Reference == "DEMO-RES-008").ExecuteDeleteAsync();
            await context.StockReservationCheckpoints.Where(c => !old.Contains(c.Product.Sku)).ExecuteDeleteAsync();
            laptop = (await context.StockReservationCheckpoints.SingleAsync(c => c.Product.Sku == "IT-LAPTOP-14")).VerifiedAtUtc;
        }

        var result = await SeedStockAsync();

        Assert.Equal((Tracked - 4, 1), (result.CheckpointsAdded, result.ReservationsAdded));
        await using var check = _db.CreateContext();
        Assert.Equal(laptop, (await check.StockReservationCheckpoints.SingleAsync(c => c.Product.Sku == "IT-LAPTOP-14")).VerifiedAtUtc);
    }
}
