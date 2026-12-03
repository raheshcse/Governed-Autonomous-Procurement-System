using System.Text.Json;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Infrastructure.Tests;

/// <summary>
/// Pure data tests (no database) for the multi-industry sample catalogue: which industries exist,
/// that the two rich demo industries are present and well-formed, and that they stay clearly separate.
/// </summary>
public class IndustryDatasetTests
{
    private const string Automotive = "automotive-logistics";
    private const string Healthcare = "healthcare";

    private static IndustryOption Industry(string code) => SampleIndustries.All.Single(i => i.Code == code);

    private static List<SampleCatalogue.ProductSeed> ProductsOf(string code) =>
        SampleCatalogue.Products.Where(p => Industry(code).CategoryNames.Contains(p.CategoryName)).ToList();

    private static int? ReorderLevel(SampleCatalogue.ProductSeed product)
    {
        using var document = JsonDocument.Parse(product.AttributesJson);
        return document.RootElement.TryGetProperty("reorder_level", out var value) ? value.GetInt32() : null;
    }

    // ---------- the industry options ----------

    [Fact]
    public void The_seven_intended_industry_options_are_listed_in_order()
    {
        Assert.Equal(
            new[] { "General Procurement", "Automotive & Logistics", "Healthcare", "Manufacturing", "Construction", "Hospitality", "IT & Corporate" },
            SampleIndustries.All.Select(i => i.DisplayName));
        Assert.Equal(SampleIndustries.All.Count, SampleIndustries.All.Select(i => i.Code).Distinct().Count());
    }

    [Fact]
    public void Only_general_automotive_and_healthcare_have_demo_data_so_far()
    {
        Assert.Equal(
            new[] { "general", Automotive, Healthcare },
            SampleIndustries.All.Where(i => i.HasDemoDataset).Select(i => i.Code));
        Assert.All(
            SampleIndustries.All.Where(i => !i.HasDemoDataset),
            i => Assert.Empty(i.CategoryNames));
    }

    [Fact]
    public void Every_sample_category_belongs_to_exactly_one_industry()
    {
        foreach (var category in SampleCatalogue.Categories)
        {
            var owners = SampleIndustries.All.Count(i => i.CategoryNames.Contains(category.Name));
            Assert.True(owners == 1, $"Category '{category.Name}' belongs to {owners} industries; expected exactly 1.");
        }

        var known = SampleCatalogue.Categories.Select(c => c.Name).ToHashSet();
        foreach (var name in SampleIndustries.All.SelectMany(i => i.CategoryNames))
        {
            Assert.Contains(name, known);
        }
    }

    // ---------- the two rich demo industries ----------

    [Theory]
    [InlineData(Automotive)]
    [InlineData(Healthcare)]
    public void A_rich_industry_has_enough_categories_products_and_suppliers(string code)
    {
        var products = ProductsOf(code);
        var supplierNames = products.Select(p => p.SupplierName).Distinct().ToList();
        var knownSuppliers = SampleCatalogue.Suppliers.Select(s => s.Name).ToHashSet();

        Assert.True(Industry(code).CategoryNames.Count >= 5);
        Assert.True(products.Count >= 12, $"{code} should have at least 12 products.");
        Assert.True(supplierNames.Count >= 3, $"{code} should use at least 3 suppliers.");
        Assert.All(supplierNames, name => Assert.Contains(name, knownSuppliers));
        Assert.All(Industry(code).CategoryNames, name => Assert.Contains(products, p => p.CategoryName == name));
    }

    [Theory]
    [InlineData(Automotive)]
    [InlineData(Healthcare)]
    public void A_rich_industry_shows_stock_scenarios_out_of_stock_below_reorder_level_and_healthy(string code)
    {
        var tracked = ProductsOf(code).Where(p => p.TracksStock).ToList();

        Assert.Contains(tracked, p => p.StockQuantity == 0);
        Assert.Contains(tracked, p => p.StockQuantity > 0 && ReorderLevel(p) is { } level && p.StockQuantity < level);
        Assert.Contains(tracked, p => ReorderLevel(p) is { } level && p.StockQuantity >= level);

        var withReorderLevel = tracked.Count(p => ReorderLevel(p) is not null);
        Assert.True(withReorderLevel * 4 >= tracked.Count * 3, "At least 75% of stocked products should have a reorder level.");
    }

    [Theory]
    [InlineData(Automotive, SupplierComplianceStatus.Pending, SupplierComplianceStatus.Suspended)]
    [InlineData(Healthcare, SupplierComplianceStatus.Pending, SupplierComplianceStatus.Blocked)]
    public void A_rich_industry_includes_products_from_suppliers_that_are_not_approved(
        string code, SupplierComplianceStatus first, SupplierComplianceStatus second)
    {
        var statusByName = SampleCatalogue.Suppliers.ToDictionary(s => s.Name, s => s.Status);
        var statuses = ProductsOf(code).Select(p => statusByName[p.SupplierName]).ToHashSet();

        Assert.Contains(SupplierComplianceStatus.Approved, statuses);
        Assert.Contains(first, statuses);
        Assert.Contains(second, statuses);
    }

    [Fact]
    public void Automotive_and_healthcare_are_clearly_separate()
    {
        var automotive = ProductsOf(Automotive);
        var healthcare = ProductsOf(Healthcare);

        Assert.Empty(automotive.Select(p => p.Sku).Intersect(healthcare.Select(p => p.Sku)));
        Assert.Empty(automotive.Select(p => p.SupplierName).Intersect(healthcare.Select(p => p.SupplierName)));
        Assert.Empty(Industry(Automotive).CategoryNames.Intersect(Industry(Healthcare).CategoryNames));
    }

    [Fact]
    public void The_original_general_procurement_data_is_still_there()
    {
        Assert.True(ProductsOf("general").Count >= 20);
        Assert.Contains(SampleCatalogue.Products, p => p.Sku == "OFF-PAPER-A4-500");
        Assert.Contains(SampleCatalogue.Products, p => p.Sku == "IT-LAPTOP-14");
        Assert.Contains(SampleCatalogue.Suppliers, s => s.Name == "Pacific Office Supplies Ltd");
    }

    // ---------- hygiene ----------

    [Fact]
    public void Sample_text_contains_no_contact_details_or_web_addresses()
    {
        var texts = SampleCatalogue.Suppliers.Select(s => s.Name)
            .Concat(SampleCatalogue.Products.SelectMany(p => new[] { p.Name, p.Description, p.AttributesJson }));

        foreach (var text in texts)
        {
            Assert.DoesNotContain("@", text);
            Assert.DoesNotContain("http", text, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("www.", text, StringComparison.OrdinalIgnoreCase);
        }
    }
}
