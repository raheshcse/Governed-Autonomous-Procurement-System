namespace Procurement.Api.Catalogue;

/// <summary>Read-only catalogue questions. Controllers only call this; they hold no query logic.</summary>
public interface ICatalogueQueries
{
    Task<IReadOnlyList<SupplierDto>> GetSuppliersAsync(CancellationToken cancellationToken);
    Task<SupplierDto?> GetSupplierAsync(int id, CancellationToken cancellationToken);

    Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken);
    Task<CategoryDto?> GetCategoryAsync(int id, CancellationToken cancellationToken);

    Task<IReadOnlyList<ProductDto>> GetProductsAsync(ProductFilter filter, CancellationToken cancellationToken);
    Task<ProductDto?> GetProductAsync(int id, CancellationToken cancellationToken);
}
