namespace Procurement.Core.Domain.Entities;

/// <summary>A group of products, for example "IT equipment" containing "Laptops". A category may have a parent.</summary>
public class ProductCategory
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;

    /// <summary>Null for a top-level category.</summary>
    public int? ParentCategoryId { get; set; }
    public ProductCategory? ParentCategory { get; set; }
    public List<ProductCategory> Children { get; set; } = new();

    public List<CategoryAttributeDefinition> AttributeDefinitions { get; set; } = new();
    public List<Product> Products { get; set; } = new();
}
