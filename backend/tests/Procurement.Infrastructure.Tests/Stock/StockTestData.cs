using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Persistence;
using Procurement.Infrastructure.Stock;

namespace Procurement.Infrastructure.Tests.Stock;

/// <summary>Helpers for the stock tests: a fixed clock and direct row creation (the provider never writes, so tests write rows themselves).</summary>
internal static class StockTestData
{
    public static readonly DateTimeOffset Now = new(2026, 6, 15, 2, 0, 0, TimeSpan.Zero);

    /// <summary>A moment safely before <see cref="Now"/>, used for "created" and "verified" times.</summary>
    public static DateTime Earlier => Now.UtcDateTime.AddDays(-1);

    public sealed class StockClock : IGovernanceClock
    {
        public StockClock(DateTimeOffset now) => UtcNow = now;

        public DateTimeOffset UtcNow { get; }
    }

    public static DbStockEvidenceProvider Provider(ProcurementDbContext context, DateTimeOffset? now = null) =>
        new(context, new StockClock(now ?? Now));

    private static async Task<int> CategoryAsync(ProcurementDbContext context)
    {
        var existing = await context.ProductCategories.Where(c => c.Name == "General").Select(c => (int?)c.Id).FirstOrDefaultAsync();
        if (existing is { } id)
        {
            return id;
        }

        var category = new ProductCategory { Name = "General" };
        context.ProductCategories.Add(category);
        await context.SaveChangesAsync();
        return category.Id;
    }

    public static async Task<int> AddSupplierAsync(ProcurementDbContext context, string name = "Supplier A")
    {
        var supplier = new Supplier { Name = name, ComplianceStatus = SupplierComplianceStatus.Approved };
        context.Suppliers.Add(supplier);
        await context.SaveChangesAsync();
        return supplier.Id;
    }

    public static async Task<int> AddProductAsync(
        ProcurementDbContext context,
        int supplierId,
        string sku = "SKU-A",
        int stock = 500,
        string unit = "each",
        bool tracksStock = true,
        bool isActive = true)
    {
        var product = new Product
        {
            Sku = sku,
            Name = "Test product " + sku,
            Description = "Used in a stock test",
            CategoryId = await CategoryAsync(context),
            SupplierId = supplierId,
            UnitOfMeasure = unit,
            UnitPriceCents = 1000,
            TracksStock = tracksStock,
            StockQuantity = stock,
            IsActive = isActive,
        };
        context.Products.Add(product);
        await context.SaveChangesAsync();
        return product.Id;
    }

    /// <summary>The usual starting point: Supplier A with product SKU-A (500 each in stock). Returns (supplierId, productId).</summary>
    public static async Task<(int SupplierId, int ProductId)> AddSupplierWithProductAsync(
        ProcurementDbContext context,
        string supplierName = "Supplier A",
        string sku = "SKU-A",
        int stock = 500,
        string unit = "each",
        bool tracksStock = true,
        bool isActive = true)
    {
        var supplierId = await AddSupplierAsync(context, supplierName);
        var productId = await AddProductAsync(context, supplierId, sku, stock, unit, tracksStock, isActive);
        return (supplierId, productId);
    }

    public static async Task AddCheckpointAsync(ProcurementDbContext context, int productId, DateTime? verifiedAtUtc = null)
    {
        context.StockReservationCheckpoints.Add(new StockReservationCheckpoint
        {
            ProductId = productId,
            VerifiedAtUtc = verifiedAtUtc ?? Earlier,
            Source = "test",
        });
        await context.SaveChangesAsync();
    }

    public static async Task AddReservationAsync(
        ProcurementDbContext context,
        int productId,
        int supplierId,
        string reference,
        long quantity,
        StockReservationStatus status = StockReservationStatus.Active,
        string unit = "each",
        DateTime? expiresAtUtc = null,
        DateTime? createdAtUtc = null)
    {
        context.StockReservations.Add(new StockReservation
        {
            ProductId = productId,
            SupplierId = supplierId,
            Reference = reference,
            Quantity = quantity,
            UnitOfMeasure = unit,
            Status = status,
            ExpiresAtUtc = expiresAtUtc,
            CreatedAtUtc = createdAtUtc ?? Earlier,
            UpdatedAtUtc = createdAtUtc ?? Earlier,
        });
        await context.SaveChangesAsync();
    }

    /// <summary>
    /// Inserts a reservation row with plain SQL and with CHECK constraints switched off for this one statement, so tests can create the
    /// kind of damaged row (quantity 0, unknown status...) that the provider must treat as unreliable. Foreign keys stay enforced.
    /// </summary>
    public static async Task InsertRawReservationAsync(
        ProcurementDbContext context,
        int productId,
        int supplierId,
        string reference,
        long quantity,
        string status,
        string unit = "each",
        DateTime? expiresAtUtc = null,
        DateTime? createdAtUtc = null)
    {
        var created = createdAtUtc ?? Earlier;
        await context.Database.OpenConnectionAsync();
        try
        {
            await context.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = ON");
            await context.Database.ExecuteSqlInterpolatedAsync(
                $"INSERT INTO \"StockReservations\" (\"ProductId\", \"SupplierId\", \"Reference\", \"Quantity\", \"UnitOfMeasure\", \"Status\", \"ExpiresAtUtc\", \"CreatedAtUtc\", \"UpdatedAtUtc\") VALUES ({productId}, {supplierId}, {reference}, {quantity}, {unit}, {status}, {expiresAtUtc}, {created}, {created})");
            await context.Database.ExecuteSqlRawAsync("PRAGMA ignore_check_constraints = OFF");
        }
        finally
        {
            await context.Database.CloseConnectionAsync();
        }
    }

    /// <summary>A proposal for the given supplier, product and quantity, with every other field valid. PRE-02 only uses stock evidence.</summary>
    public static GovernanceProposal Proposal(int supplierId, int productId, int? quantity, string unit = "each") => new(
        RunId: "run-1",
        ConversationId: "conv-1",
        OriginalRequest: "I need safety glasses",
        ItemDescription: "safety glasses",
        IndustryCode: "construction",
        CategoryName: "Safety & PPE",
        CostCentreCode: "MFG-001",
        ProductId: productId,
        Sku: "SKU-A",
        ProductName: "Test product",
        SupplierId: supplierId,
        SupplierName: "Supplier A",
        UnitOfMeasure: unit,
        Quantity: quantity,
        UnitPriceCents: 1000,
        Currency: "NZD",
        TotalCents: quantity is { } q ? q * 1000L : null);
}
