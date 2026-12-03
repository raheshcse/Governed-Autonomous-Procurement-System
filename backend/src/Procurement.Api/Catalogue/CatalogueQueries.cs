using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Catalogue;

/// <summary>
/// Read-only catalogue queries. Every query is async, uses AsNoTracking (we never save from here),
/// and projects (LAST, after any filter or ordering) into small row shapes with ONE SQL statement each (counts and child lists
/// are part of that statement), so there is no N+1 pattern. Small in-memory mapping happens afterwards
/// for things SQL cannot do: parsing JSON text and marking SQLite dates as UTC.
/// </summary>
public sealed class CatalogueQueries : ICatalogueQueries
{
    private readonly ProcurementDbContext _db;

    public CatalogueQueries(ProcurementDbContext db) => _db = db;

    // ---------- suppliers ----------

    public async Task<IReadOnlyList<SupplierDto>> GetSuppliersAsync(CancellationToken cancellationToken)
    {
        // Order the ENTITIES first, project to the DTO last (EF cannot order by a property of a constructed DTO).
        var rows = await ProjectSuppliers(_db.Set<Supplier>().AsNoTracking().OrderBy(s => s.Name))
            .ToListAsync(cancellationToken);
        return rows.Select(ToUtc).ToList();
    }

    public async Task<SupplierDto?> GetSupplierAsync(int id, CancellationToken cancellationToken)
    {
        var row = await ProjectSuppliers(_db.Set<Supplier>().AsNoTracking().Where(s => s.Id == id))
            .FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : ToUtc(row);
    }

    private static IQueryable<SupplierDto> ProjectSuppliers(IQueryable<Supplier> suppliers) =>
        suppliers.Select(s => new SupplierDto(s.Id, s.Name, s.ComplianceStatus, s.CreatedAtUtc, s.Products.Count()));

    private static SupplierDto ToUtc(SupplierDto dto) => dto with { CreatedAtUtc = AsUtc(dto.CreatedAtUtc) };

    // ---------- categories ----------

    private sealed record DefinitionRow(int Id, string Key, string Label, AttributeDataType DataType, bool IsRequired, string? AllowedValuesJson);

    private sealed record CategoryRow(int Id, string Name, int? ParentCategoryId, int ProductCount, List<DefinitionRow> Definitions);

    public async Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken)
    {
        var rows = await ProjectCategories(_db.Set<ProductCategory>().AsNoTracking().OrderBy(c => c.Name))
            .ToListAsync(cancellationToken);
        return rows.Select(ToDto).ToList();
    }

    public async Task<CategoryDto?> GetCategoryAsync(int id, CancellationToken cancellationToken)
    {
        var row = await ProjectCategories(_db.Set<ProductCategory>().AsNoTracking().Where(c => c.Id == id))
            .FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDto(row);
    }

    private static IQueryable<CategoryRow> ProjectCategories(IQueryable<ProductCategory> categories) =>
        categories
            .Select(c => new CategoryRow(
                c.Id,
                c.Name,
                c.ParentCategoryId,
                c.Products.Count(),
                c.AttributeDefinitions
                    .OrderBy(d => d.Id)
                    .Select(d => new DefinitionRow(d.Id, d.Key, d.Label, d.DataType, d.IsRequired, d.AllowedValuesJson))
                    .ToList()));

    private static CategoryDto ToDto(CategoryRow row) =>
        new(
            row.Id,
            row.Name,
            row.ParentCategoryId,
            row.ProductCount,
            row.Definitions
                .Select(d => new AttributeDefinitionDto(d.Id, d.Key, d.Label, d.DataType, d.IsRequired, ParseAllowedValues(d.AllowedValuesJson)))
                .ToList());

    private static IReadOnlyList<string>? ParseAllowedValues(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<List<string>>(json);
        }
        catch (JsonException)
        {
            return null; // Bad JSON in the database should not break the whole catalogue response.
        }
    }

    // ---------- products ----------

    private sealed record ProductRow(
        int Id,
        string Sku,
        string Name,
        string Description,
        int CategoryId,
        string CategoryName,
        int SupplierId,
        string SupplierName,
        SupplierComplianceStatus SupplierStatus,
        string UnitOfMeasure,
        long UnitPriceCents,
        bool TracksStock,
        int StockQuantity,
        bool IsActive,
        string AttributesJson,
        DateTime UpdatedAtUtc);

    public async Task<IReadOnlyList<ProductDto>> GetProductsAsync(ProductFilter filter, CancellationToken cancellationToken)
    {
        // Filters and ordering are applied to the ENTITIES first; the projection to a row comes last.
        var query = _db.Set<Product>().AsNoTracking();

        if (filter.CategoryId is { } categoryId)
        {
            query = query.Where(p => p.CategoryId == categoryId);
        }

        if (filter.SupplierId is { } supplierId)
        {
            query = query.Where(p => p.SupplierId == supplierId);
        }

        if (filter.IsActive is { } isActive)
        {
            query = query.Where(p => p.IsActive == isActive);
        }

        var rows = await ProjectProducts(query.OrderBy(p => p.Name).ThenBy(p => p.Id)).ToListAsync(cancellationToken);
        return rows.Select(ToDto).ToList();
    }

    public async Task<ProductDto?> GetProductAsync(int id, CancellationToken cancellationToken)
    {
        var row = await ProjectProducts(_db.Set<Product>().AsNoTracking().Where(p => p.Id == id))
            .FirstOrDefaultAsync(cancellationToken);
        return row is null ? null : ToDto(row);
    }

    private static IQueryable<ProductRow> ProjectProducts(IQueryable<Product> products) =>
        products
            .Select(p => new ProductRow(
                p.Id,
                p.Sku,
                p.Name,
                p.Description,
                p.CategoryId,
                p.Category.Name,
                p.SupplierId,
                p.Supplier.Name,
                p.Supplier.ComplianceStatus,
                p.UnitOfMeasure,
                p.UnitPriceCents,
                p.TracksStock,
                p.StockQuantity,
                p.IsActive,
                p.AttributesJson,
                p.UpdatedAtUtc));

    private static ProductDto ToDto(ProductRow row) =>
        new(
            row.Id,
            row.Sku,
            row.Name,
            row.Description,
            new CategoryRefDto(row.CategoryId, row.CategoryName),
            new SupplierRefDto(row.SupplierId, row.SupplierName, row.SupplierStatus),
            row.UnitOfMeasure,
            row.UnitPriceCents,
            Currency.Code,
            row.TracksStock,
            row.TracksStock ? row.StockQuantity : null, // a service has no stock level to show
            row.IsActive,
            ParseAttributes(row.AttributesJson),
            AsUtc(row.UpdatedAtUtc));

    private static JsonElement ParseAttributes(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(string.IsNullOrWhiteSpace(json) ? "{}" : json);
            return document.RootElement.Clone();
        }
        catch (JsonException)
        {
            using var empty = JsonDocument.Parse("{}");
            return empty.RootElement.Clone();
        }
    }

    // SQLite stores dates as text and EF returns them with "unspecified" kind. We always save UTC,
    // so mark them UTC and the JSON shows a trailing Z instead of an ambiguous local-looking time.
    private static DateTime AsUtc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
