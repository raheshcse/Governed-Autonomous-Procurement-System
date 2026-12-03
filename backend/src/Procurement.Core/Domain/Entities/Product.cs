namespace Procurement.Core.Domain.Entities;

/// <summary>Something that can be ordered: a laptop, a box of paper, a steel plate, a brake pad...</summary>
public class Product
{
    public int Id { get; set; }

    /// <summary>Stock-keeping unit. Unique across all products.</summary>
    public string Sku { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Description { get; set; } = string.Empty;

    public int CategoryId { get; set; }
    public ProductCategory Category { get; set; } = null!;

    public int SupplierId { get; set; }
    public Supplier Supplier { get; set; } = null!;

    /// <summary>What one unit is, for example "each", "box" or "kg". Quantities are whole numbers of this unit.</summary>
    public string UnitOfMeasure { get; set; } = "each";

    /// <summary>Price of one unit in whole NZD cents (123456 = NZ$1,234.56). Never a floating-point number.</summary>
    public long UnitPriceCents { get; set; }

    /// <summary>If false, stock is not limited (for example made-to-order items) and <see cref="StockQuantity"/> is ignored.</summary>
    public bool TracksStock { get; set; }
    public int StockQuantity { get; set; }
    public bool IsActive { get; set; } = true;

    /// <summary>Configurable attributes as a JSON object, for example {"ram_gb":16}. Defined per category.</summary>
    public string AttributesJson { get; set; } = "{}";

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
    public DateTime UpdatedAtUtc { get; set; } = DateTime.UtcNow;
}
