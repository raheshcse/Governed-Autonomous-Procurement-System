using System.Text.Json;
using Procurement.Core.Domain.Enums;

namespace Procurement.Api.Catalogue;

// DTOs = the exact shapes sent over HTTP. They are separate from the EF Core entities on purpose,
// so database details (navigation properties, JSON-as-string columns) never leak into the API.

public sealed record SupplierDto(
    int Id,
    string Name,
    SupplierComplianceStatus ComplianceStatus,
    DateTime CreatedAtUtc,
    int ProductCount);

public sealed record AttributeDefinitionDto(
    int Id,
    string Key,
    string Label,
    AttributeDataType DataType,
    bool IsRequired,
    IReadOnlyList<string>? AllowedValues);

public sealed record CategoryDto(
    int Id,
    string Name,
    int? ParentCategoryId,
    int ProductCount,
    IReadOnlyList<AttributeDefinitionDto> AttributeDefinitions);

public sealed record CategoryRefDto(int Id, string Name);

public sealed record SupplierRefDto(int Id, string Name, SupplierComplianceStatus ComplianceStatus);

public sealed record ProductDto(
    int Id,
    string Sku,
    string Name,
    string Description,
    CategoryRefDto Category,
    SupplierRefDto Supplier,
    string UnitOfMeasure,
    long UnitPriceCents,
    string Currency,
    bool TracksStock,
    int? StockQuantity,
    bool IsActive,
    JsonElement Attributes,
    DateTime UpdatedAtUtc);

/// <summary>Optional filters for the product list. A null value means "do not filter on this".</summary>
public sealed record ProductFilter(int? CategoryId, int? SupplierId, bool? IsActive);
