using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Catalogue;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Tests;

public class CatalogueEndpointTests : IClassFixture<CatalogueApiFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly CatalogueApiFactory _factory;
    private readonly HttpClient _client;

    public CatalogueEndpointTests(CatalogueApiFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task<T> GetAsync<T>(string url)
    {
        var response = await _client.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<T>(JsonOptions);
        return body!;
    }

    // ---------- suppliers ----------

    [Fact]
    public async Task Supplier_list_returns_the_seeded_suppliers_in_name_order()
    {
        var suppliers = await GetAsync<List<SupplierDto>>("/api/suppliers");

        Assert.Equal(SampleCatalogue.Suppliers.Count, suppliers.Count);
        Assert.Equal(suppliers.Select(s => s.Name).OrderBy(n => n, StringComparer.Ordinal), suppliers.Select(s => s.Name));
        Assert.Contains(suppliers, s => s.Name == "Budget Bulk Traders" && s.ComplianceStatus == SupplierComplianceStatus.Pending);
        Assert.All(suppliers, s => Assert.Equal(DateTimeKind.Utc, s.CreatedAtUtc.Kind));
    }

    [Fact]
    public async Task Supplier_by_id_returns_that_supplier_with_its_product_count()
    {
        var suppliers = await GetAsync<List<SupplierDto>>("/api/suppliers");
        var kiwi = suppliers.Single(s => s.Name == "Kiwi IT Distribution");

        var supplier = await GetAsync<SupplierDto>($"/api/suppliers/{kiwi.Id}");

        Assert.Equal("Kiwi IT Distribution", supplier.Name);
        Assert.Equal(SupplierComplianceStatus.Approved, supplier.ComplianceStatus);
        Assert.Equal(SampleCatalogue.Products.Count(p => p.SupplierName == "Kiwi IT Distribution"), supplier.ProductCount);
    }

    [Fact]
    public async Task Missing_supplier_returns_404()
    {
        var response = await _client.GetAsync("/api/suppliers/999999");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------- categories ----------

    [Fact]
    public async Task Category_list_includes_attribute_definitions()
    {
        var categories = await GetAsync<List<CategoryDto>>("/api/categories");

        Assert.Equal(SampleCatalogue.Categories.Count, categories.Count);
        var office = categories.Single(c => c.Name == "Office Supplies");
        Assert.Equal(SampleCatalogue.Attributes.Count(a => a.CategoryName == "Office Supplies"), office.AttributeDefinitions.Count);

        var packSize = office.AttributeDefinitions.Single(d => d.Key == "pack_size");
        Assert.True(packSize.IsRequired);
        Assert.Equal(AttributeDataType.Number, packSize.DataType);
        Assert.Null(packSize.AllowedValues);

        var colour = office.AttributeDefinitions.Single(d => d.Key == "colour");
        Assert.Equal(AttributeDataType.Choice, colour.DataType);
        Assert.Equal(new[] { "Black", "Blue", "White", "Assorted" }, colour.AllowedValues);
    }

    [Fact]
    public async Task Category_by_id_returns_that_category()
    {
        var categories = await GetAsync<List<CategoryDto>>("/api/categories");
        var safety = categories.Single(c => c.Name == "Safety & PPE");

        var category = await GetAsync<CategoryDto>($"/api/categories/{safety.Id}");

        Assert.Equal("Safety & PPE", category.Name);
        Assert.Equal(SampleCatalogue.Products.Count(p => p.CategoryName == "Safety & PPE"), category.ProductCount);
        Assert.Equal(3, category.AttributeDefinitions.Count);
    }

    [Fact]
    public async Task Missing_category_returns_404()
    {
        var response = await _client.GetAsync("/api/categories/999999");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------- products ----------

    [Fact]
    public async Task Product_list_returns_every_seeded_product()
    {
        var products = await GetAsync<List<ProductDto>>("/api/products");

        Assert.Equal(SampleCatalogue.Products.Count, products.Count);
        Assert.Equal(products.Count, products.Select(p => p.Sku).Distinct().Count());
    }

    [Fact]
    public async Task Product_by_id_returns_full_details()
    {
        var all = await GetAsync<List<ProductDto>>("/api/products");
        var listed = all.Single(p => p.Sku == "OFF-PAPER-A4-500");

        var product = await GetAsync<ProductDto>($"/api/products/{listed.Id}");

        Assert.Equal("A4 copy paper, 500 sheets", product.Name);
        Assert.Equal("Office Supplies", product.Category.Name);
        Assert.Equal("Pacific Office Supplies Ltd", product.Supplier.Name);
        Assert.Equal(SupplierComplianceStatus.Approved, product.Supplier.ComplianceStatus);
        Assert.Equal(899, product.UnitPriceCents);
        Assert.Equal("NZD", product.Currency);
        Assert.True(product.TracksStock);
        Assert.Equal(420, product.StockQuantity);
        Assert.True(product.IsActive);
        Assert.Equal("Paperlux", product.Attributes.GetProperty("brand").GetString());
        Assert.Equal(500, product.Attributes.GetProperty("pack_size").GetInt32());
        Assert.Equal(DateTimeKind.Utc, product.UpdatedAtUtc.Kind);
    }

    [Fact]
    public async Task A_service_product_has_no_stock_quantity()
    {
        var products = await GetAsync<List<ProductDto>>("/api/products");
        var service = products.Single(p => p.Sku == "SRV-WINDOW-MTH");

        Assert.False(service.TracksStock);
        Assert.Null(service.StockQuantity);
    }

    [Fact]
    public async Task Missing_product_returns_404()
    {
        var response = await _client.GetAsync("/api/products/999999");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task A_non_numeric_id_does_not_match_any_route()
    {
        var response = await _client.GetAsync("/api/products/abc");
        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    // ---------- filters ----------

    [Fact]
    public async Task Products_can_be_filtered_by_category()
    {
        var categories = await GetAsync<List<CategoryDto>>("/api/categories");
        var it = categories.Single(c => c.Name == "IT Equipment");

        var products = await GetAsync<List<ProductDto>>($"/api/products?categoryId={it.Id}");

        Assert.Equal(SampleCatalogue.Products.Count(p => p.CategoryName == "IT Equipment"), products.Count);
        Assert.All(products, p => Assert.Equal(it.Id, p.Category.Id));
    }

    [Fact]
    public async Task Products_can_be_filtered_by_supplier()
    {
        var suppliers = await GetAsync<List<SupplierDto>>("/api/suppliers");
        var southern = suppliers.Single(s => s.Name == "Southern Industrial & Safety Ltd");

        var products = await GetAsync<List<ProductDto>>($"/api/products?supplierId={southern.Id}");

        Assert.Equal(SampleCatalogue.Products.Count(p => p.SupplierName == "Southern Industrial & Safety Ltd"), products.Count);
        Assert.All(products, p => Assert.Equal(southern.Id, p.Supplier.Id));
    }

    [Fact]
    public async Task Category_and_supplier_filters_can_be_combined()
    {
        var categories = await GetAsync<List<CategoryDto>>("/api/categories");
        var suppliers = await GetAsync<List<SupplierDto>>("/api/suppliers");
        var office = categories.Single(c => c.Name == "Office Supplies");
        var budget = suppliers.Single(s => s.Name == "Budget Bulk Traders");

        var products = await GetAsync<List<ProductDto>>($"/api/products?categoryId={office.Id}&supplierId={budget.Id}");

        var single = Assert.Single(products);
        Assert.Equal("OFF-PAPER-A4-CTN", single.Sku);
    }

    [Fact]
    public async Task Products_can_be_filtered_by_active_status()
    {
        var inactive = await GetAsync<List<ProductDto>>("/api/products?isActive=false");
        var active = await GetAsync<List<ProductDto>>("/api/products?isActive=true");

        Assert.Equal(SampleCatalogue.Products.Count(p => !p.IsActive), inactive.Count);
        Assert.All(inactive, p => Assert.False(p.IsActive));
        Assert.Equal(SampleCatalogue.Products.Count(p => p.IsActive), active.Count);
    }

    [Fact]
    public async Task Filtering_by_an_unknown_category_returns_an_empty_list_not_an_error()
    {
        var products = await GetAsync<List<ProductDto>>("/api/products?categoryId=999999");
        Assert.Empty(products);
    }

    // ---------- query parameter validation ----------

    [Theory]
    [InlineData("/api/products?categoryId=0")]
    [InlineData("/api/products?categoryId=-1")]
    [InlineData("/api/products?supplierId=0")]
    [InlineData("/api/products?categoryId=abc")]
    [InlineData("/api/products?isActive=maybe")]
    public async Task Invalid_query_parameters_return_400(string url)
    {
        var response = await _client.GetAsync(url);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    // ---------- seeding at startup ----------

    [Fact]
    public async Task Seeding_the_running_api_again_adds_nothing()
    {
        // Make sure the API (and its startup seeding) has run at least once.
        var before = await GetAsync<List<ProductDto>>("/api/products");

        using var scope = _factory.Services.CreateScope();
        var seeder = scope.ServiceProvider.GetRequiredService<CatalogueSeeder>();
        var result = await seeder.SeedAsync();

        Assert.Equal(0, result.TotalAdded);
        var after = await GetAsync<List<ProductDto>>("/api/products");
        Assert.Equal(before.Count, after.Count);
    }
}
