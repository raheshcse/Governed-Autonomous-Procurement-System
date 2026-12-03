using Procurement.Core.Domain.Enums;

namespace Procurement.Core.Domain.Entities;

/// <summary>
/// Describes one extra attribute that products in a category may have, for example "ram_gb" (a number)
/// for laptops or "grade" (a choice) for raw materials. This is how product attributes stay configurable.
/// </summary>
public class CategoryAttributeDefinition
{
    public int Id { get; set; }
    public int CategoryId { get; set; }
    public ProductCategory Category { get; set; } = null!;

    /// <summary>Machine-friendly name used as the key inside <see cref="Product.AttributesJson"/>.</summary>
    public string Key { get; set; } = string.Empty;

    /// <summary>Human-friendly label shown in the UI.</summary>
    public string Label { get; set; } = string.Empty;

    public AttributeDataType DataType { get; set; } = AttributeDataType.Text;
    public bool IsRequired { get; set; }

    /// <summary>For Choice attributes: a JSON array of allowed values, for example ["A","B"]. Otherwise null.</summary>
    public string? AllowedValuesJson { get; set; }
}
