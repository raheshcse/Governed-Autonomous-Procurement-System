using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Seeding;

/// <summary>How many NEW rows a seeding run added. All zeros means the data was already there.</summary>
public sealed record CatalogueSeedResult(int SuppliersAdded, int CategoriesAdded, int AttributeDefinitionsAdded, int ProductsAdded)
{
    public int TotalAdded => SuppliersAdded + CategoriesAdded + AttributeDefinitionsAdded + ProductsAdded;
}

/// <summary>
/// Adds the sample catalogue, safely, any number of times.
/// Rule: look each item up by its natural key (supplier Name, category Name, category+attribute Key, product Sku)
/// and INSERT ONLY if it is missing. It never updates or deletes anything that already exists,
/// so edited or unrelated data is left alone. Everything happens in one transaction.
/// </summary>
public sealed class CatalogueSeeder
{
    private readonly ProcurementDbContext _db;

    public CatalogueSeeder(ProcurementDbContext db) => _db = db;

    public async Task<CatalogueSeedResult> SeedAsync(CancellationToken cancellationToken = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var now = DateTime.UtcNow;

        // 1. Suppliers
        var existingSuppliers = await _db.Set<Supplier>().AsNoTracking()
            .Select(s => s.Name).ToListAsync(cancellationToken);
        var knownSuppliers = new HashSet<string>(existingSuppliers, StringComparer.OrdinalIgnoreCase);
        var newSuppliers = SampleCatalogue.Suppliers
            .Where(s => knownSuppliers.Add(s.Name))
            .Select(s => new Supplier { Name = s.Name, ComplianceStatus = s.Status, CreatedAtUtc = now })
            .ToList();
        _db.Set<Supplier>().AddRange(newSuppliers);

        // 2. Categories
        var existingCategories = await _db.Set<ProductCategory>().AsNoTracking()
            .Select(c => c.Name).ToListAsync(cancellationToken);
        var knownCategories = new HashSet<string>(existingCategories, StringComparer.OrdinalIgnoreCase);
        var newCategories = SampleCatalogue.Categories
            .Where(c => knownCategories.Add(c.Name))
            .Select(c => new ProductCategory { Name = c.Name })
            .ToList();
        _db.Set<ProductCategory>().AddRange(newCategories);

        // Save so the new rows get their database IDs, then look up IDs by name.
        await _db.SaveChangesAsync(cancellationToken);

        var supplierIds = await _db.Set<Supplier>().AsNoTracking()
            .ToDictionaryAsync(s => s.Name, s => s.Id, StringComparer.OrdinalIgnoreCase, cancellationToken);
        var categoryIds = await _db.Set<ProductCategory>().AsNoTracking()
            .ToDictionaryAsync(c => c.Name, c => c.Id, StringComparer.OrdinalIgnoreCase, cancellationToken);

        // 3. Attribute definitions (unique per category + key)
        var existingDefinitions = await _db.Set<CategoryAttributeDefinition>().AsNoTracking()
            .Select(d => new { d.CategoryId, d.Key }).ToListAsync(cancellationToken);
        var knownDefinitions = new HashSet<(int CategoryId, string Key)>(
            existingDefinitions.Select(d => (d.CategoryId, d.Key)));
        var newDefinitions = new List<CategoryAttributeDefinition>();
        foreach (var seed in SampleCatalogue.Attributes)
        {
            var categoryId = categoryIds[seed.CategoryName];
            if (!knownDefinitions.Add((categoryId, seed.Key)))
            {
                continue;
            }

            newDefinitions.Add(new CategoryAttributeDefinition
            {
                CategoryId = categoryId,
                Key = seed.Key,
                Label = seed.Label,
                DataType = seed.DataType,
                IsRequired = seed.IsRequired,
                AllowedValuesJson = seed.AllowedValues is null ? null : JsonSerializer.Serialize(seed.AllowedValues),
            });
        }

        _db.Set<CategoryAttributeDefinition>().AddRange(newDefinitions);

        // 4. Products (unique by SKU)
        var existingSkus = await _db.Set<Product>().AsNoTracking()
            .Select(p => p.Sku).ToListAsync(cancellationToken);
        var knownSkus = new HashSet<string>(existingSkus, StringComparer.OrdinalIgnoreCase);
        var newProducts = SampleCatalogue.Products
            .Where(p => knownSkus.Add(p.Sku))
            .Select(p => new Product
            {
                Sku = p.Sku,
                Name = p.Name,
                Description = p.Description,
                CategoryId = categoryIds[p.CategoryName],
                SupplierId = supplierIds[p.SupplierName],
                UnitOfMeasure = p.UnitOfMeasure,
                UnitPriceCents = p.UnitPriceCents,
                TracksStock = p.TracksStock,
                StockQuantity = p.StockQuantity,
                IsActive = p.IsActive,
                AttributesJson = p.AttributesJson,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            })
            .ToList();
        _db.Set<Product>().AddRange(newProducts);

        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        return new CatalogueSeedResult(newSuppliers.Count, newCategories.Count, newDefinitions.Count, newProducts.Count);
    }
}
