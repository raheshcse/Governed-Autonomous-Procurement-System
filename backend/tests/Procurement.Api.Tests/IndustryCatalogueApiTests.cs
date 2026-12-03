using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Procurement.Api.Catalogue;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Tests;

/// <summary>Checks that the automotive and healthcare sample data is really returned by the existing catalogue API.</summary>
public class IndustryCatalogueApiTests : IClassFixture<CatalogueApiFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly HttpClient _client;

    public IndustryCatalogueApiTests(CatalogueApiFactory factory) => _client = factory.CreateClient();

    private async Task<T> GetAsync<T>(string url) => (await _client.GetFromJsonAsync<T>(url, JsonOptions))!;

    [Fact]
    public async Task Every_category_of_every_configured_industry_is_returned_by_the_api()
    {
        var categories = await GetAsync<List<CategoryDto>>("/api/categories");
        var returned = categories.Select(c => c.Name).ToHashSet();

        foreach (var industry in SampleIndustries.All.Where(i => i.HasDemoDataset))
        {
            Assert.All(industry.CategoryNames, name => Assert.Contains(name, returned));
        }
    }

    [Theory]
    [InlineData("automotive-logistics")]
    [InlineData("healthcare")]
    public async Task Products_of_an_industry_can_be_found_category_by_category(string code)
    {
        var industry = SampleIndustries.All.Single(i => i.Code == code);
        var categories = await GetAsync<List<CategoryDto>>("/api/categories");

        var found = 0;
        foreach (var name in industry.CategoryNames)
        {
            var category = categories.Single(c => c.Name == name);
            var products = await GetAsync<List<ProductDto>>($"/api/products?categoryId={category.Id}");
            Assert.NotEmpty(products);
            Assert.All(products, p => Assert.Equal(name, p.Category.Name));
            Assert.Equal(products.Count, category.ProductCount);
            found += products.Count;
        }

        Assert.Equal(SampleCatalogue.Products.Count(p => industry.CategoryNames.Contains(p.CategoryName)), found);
    }

    [Fact]
    public async Task A_healthcare_product_returns_its_configured_attributes_and_supplier()
    {
        var products = await GetAsync<List<ProductDto>>("/api/products");
        var mask = products.Single(p => p.Sku == "PPE-MASK-50");

        Assert.Equal("Personal Protective Equipment", mask.Category.Name);
        Assert.Equal("Aurelia Clinical Supplies Ltd", mask.Supplier.Name);
        Assert.Equal("Mask", mask.Attributes.GetProperty("ppe_type").GetString());
        Assert.True(mask.Attributes.GetProperty("single_use").GetBoolean());
        Assert.Equal(150, mask.Attributes.GetProperty("reorder_level").GetInt32());
        Assert.Equal(300, mask.StockQuantity);
    }

    [Fact]
    public async Task An_automotive_product_below_its_reorder_level_is_visible()
    {
        var products = await GetAsync<List<ProductDto>>("/api/products");
        var battery = products.Single(p => p.Sku == "VEH-BATT-12V60");

        Assert.Equal(8, battery.StockQuantity);
        Assert.Equal(10, battery.Attributes.GetProperty("reorder_level").GetInt32());
        Assert.True(battery.StockQuantity < battery.Attributes.GetProperty("reorder_level").GetInt32());
        Assert.Equal(18900, battery.UnitPriceCents);
    }

    [Fact]
    public async Task Pending_suspended_and_blocked_suppliers_are_visible_for_both_industries()
    {
        var suppliers = await GetAsync<List<SupplierDto>>("/api/suppliers");

        Assert.Equal(SupplierComplianceStatus.Pending, suppliers.Single(s => s.Name == "Rimu Brake & Drivetrain Ltd").ComplianceStatus);
        Assert.Equal(SupplierComplianceStatus.Suspended, suppliers.Single(s => s.Name == "Ironbark Tool Imports Ltd").ComplianceStatus);
        Assert.Equal(SupplierComplianceStatus.Pending, suppliers.Single(s => s.Name == "Starling PPE Imports Ltd").ComplianceStatus);
        Assert.Equal(SupplierComplianceStatus.Blocked, suppliers.Single(s => s.Name == "Halcyon Surgical Trading Ltd").ComplianceStatus);
    }

    [Fact]
    public async Task Existing_generic_products_are_still_returned_unchanged()
    {
        var products = await GetAsync<List<ProductDto>>("/api/products");
        var paper = products.Single(p => p.Sku == "OFF-PAPER-A4-500");

        Assert.Equal(899, paper.UnitPriceCents);
        Assert.Equal("Office Supplies", paper.Category.Name);
        Assert.Equal(SampleCatalogue.Products.Count, products.Count);
    }
}
