using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Infrastructure.Tests;

/// <summary>
/// Tests for the sample catalogue seeder (idempotency, safety) and for the quality of the sample data itself.
/// Every test uses its own temporary database built from the real migration.
/// </summary>
public class CatalogueSeederTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private async Task<CatalogueSeedResult> SeedAsync()
    {
        await using var context = _db.CreateContext();
        return await new CatalogueSeeder(context).SeedAsync();
    }

    private async Task<(int Suppliers, int Categories, int Definitions, int Products)> CountsAsync()
    {
        await using var context = _db.CreateContext();
        return (
            await context.Set<Supplier>().CountAsync(),
            await context.Set<ProductCategory>().CountAsync(),
            await context.Set<CategoryAttributeDefinition>().CountAsync(),
            await context.Set<Product>().CountAsync());
    }

    // ---------- seeding behaviour ----------

    [Fact]
    public async Task First_run_adds_the_whole_sample_catalogue()
    {
        var result = await SeedAsync();

        Assert.Equal(SampleCatalogue.Suppliers.Count, result.SuppliersAdded);
        Assert.Equal(SampleCatalogue.Categories.Count, result.CategoriesAdded);
        Assert.Equal(SampleCatalogue.Attributes.Count, result.AttributeDefinitionsAdded);
        Assert.Equal(SampleCatalogue.Products.Count, result.ProductsAdded);

        var counts = await CountsAsync();
        Assert.Equal(SampleCatalogue.Suppliers.Count, counts.Suppliers);
        Assert.Equal(SampleCatalogue.Categories.Count, counts.Categories);
        Assert.Equal(SampleCatalogue.Attributes.Count, counts.Definitions);
        Assert.Equal(SampleCatalogue.Products.Count, counts.Products);
    }

    [Fact]
    public async Task Running_the_seeder_again_adds_nothing()
    {
        await SeedAsync();
        var before = await CountsAsync();

        var second = await SeedAsync();
        var third = await SeedAsync();

        Assert.Equal(0, second.TotalAdded);
        Assert.Equal(0, third.TotalAdded);
        Assert.Equal(before, await CountsAsync());
    }

    [Fact]
    public async Task Existing_rows_are_never_changed_by_a_later_run()
    {
        await SeedAsync();
        await using (var context = _db.CreateContext())
        {
            var product = await context.Set<Product>().SingleAsync(p => p.Sku == "OFF-PAPER-A4-500");
            product.UnitPriceCents = 12345;
            product.StockQuantity = 7;
            product.IsActive = false;
            await context.SaveChangesAsync();
        }

        await SeedAsync();

        await using var check = _db.CreateContext();
        var after = await check.Set<Product>().AsNoTracking().SingleAsync(p => p.Sku == "OFF-PAPER-A4-500");
        Assert.Equal(12345, after.UnitPriceCents);
        Assert.Equal(7, after.StockQuantity);
        Assert.False(after.IsActive);
    }

    [Fact]
    public async Task A_supplier_that_already_exists_is_not_duplicated_or_changed()
    {
        await using (var context = _db.CreateContext())
        {
            context.Set<Supplier>().Add(new Supplier { Name = "Kiwi IT Distribution", ComplianceStatus = SupplierComplianceStatus.Blocked });
            await context.SaveChangesAsync();
        }

        await SeedAsync();

        await using var check = _db.CreateContext();
        var matches = await check.Set<Supplier>().AsNoTracking().Where(s => s.Name == "Kiwi IT Distribution").ToListAsync();
        Assert.Single(matches);
        Assert.Equal(SupplierComplianceStatus.Blocked, matches[0].ComplianceStatus);
        Assert.Equal(SampleCatalogue.Suppliers.Count, await check.Set<Supplier>().CountAsync());
    }

    [Fact]
    public async Task Unrelated_existing_data_is_left_alone()
    {
        await using (var context = _db.CreateContext())
        {
            var supplier = TestData.Supplier("My Own Supplier");
            var category = TestData.Category("My Own Category");
            context.Set<Product>().Add(TestData.Product(category, supplier, sku: "MY-OWN-1", priceCents: 555));
            await context.SaveChangesAsync();
        }

        await SeedAsync();

        await using var check = _db.CreateContext();
        var own = await check.Set<Product>().AsNoTracking().SingleAsync(p => p.Sku == "MY-OWN-1");
        Assert.Equal(555, own.UnitPriceCents);
        Assert.Equal(SampleCatalogue.Products.Count + 1, await check.Set<Product>().CountAsync());
        Assert.Equal(SampleCatalogue.Suppliers.Count + 1, await check.Set<Supplier>().CountAsync());
    }

    [Fact]
    public async Task A_deleted_sample_product_is_added_back_and_nothing_else_is()
    {
        await SeedAsync();
        await using (var context = _db.CreateContext())
        {
            var product = await context.Set<Product>().SingleAsync(p => p.Sku == "OFF-STAPLER-HD");
            context.Set<Product>().Remove(product);
            await context.SaveChangesAsync();
        }

        var result = await SeedAsync();

        Assert.Equal(1, result.ProductsAdded);
        Assert.Equal(1, result.TotalAdded);
    }

    [Fact]
    public async Task Seeding_a_database_that_only_has_the_original_generic_data_adds_the_new_industry_data()
    {
        // Simulates the development database from before the automotive and healthcare data existed:
        // one original category, supplier and product, with a price the user has edited.
        await using (var context = _db.CreateContext())
        {
            var supplier = TestData.Supplier("Aotearoa Auto Parts Wholesale");
            var category = TestData.Category(SampleCatalogue.VehiclePartsCategory);
            context.Set<Product>().Add(TestData.Product(category, supplier, sku: "VEH-OILFILT-STD", priceCents: 9999));
            await context.SaveChangesAsync();
        }

        var result = await SeedAsync();

        Assert.Equal(SampleCatalogue.Suppliers.Count - 1, result.SuppliersAdded);
        Assert.Equal(SampleCatalogue.Categories.Count - 1, result.CategoriesAdded);
        Assert.Equal(SampleCatalogue.Products.Count - 1, result.ProductsAdded);

        await using var check = _db.CreateContext();
        Assert.Equal(1, await check.Set<ProductCategory>().CountAsync(c => c.Name == SampleCatalogue.VehiclePartsCategory));
        Assert.Equal(1, await check.Set<Supplier>().CountAsync(s => s.Name == "Aotearoa Auto Parts Wholesale"));
        var edited = await check.Set<Product>().AsNoTracking().SingleAsync(p => p.Sku == "VEH-OILFILT-STD");
        Assert.Equal(9999, edited.UnitPriceCents);
        Assert.Equal(SampleCatalogue.Products.Count, await check.Set<Product>().CountAsync());
    }

    [Fact]
    public async Task Every_industry_category_exists_in_the_database_and_holds_the_expected_products()
    {
        await SeedAsync();
        await using var context = _db.CreateContext();

        foreach (var industry in SampleIndustries.All.Where(i => i.HasDemoDataset))
        {
            foreach (var categoryName in industry.CategoryNames)
            {
                var expected = SampleCatalogue.Products.Count(p => p.CategoryName == categoryName);
                var actual = await context.Set<Product>().CountAsync(p => p.Category.Name == categoryName);
                Assert.True(expected > 0, $"{categoryName} has no sample products.");
                Assert.Equal(expected, actual);
            }
        }
    }

    // ---------- quality of the sample data ----------

    [Fact]
    public void Natural_keys_in_the_sample_data_are_unique()
    {
        Assert.Equal(SampleCatalogue.Suppliers.Count, SampleCatalogue.Suppliers.Select(s => s.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(SampleCatalogue.Categories.Count, SampleCatalogue.Categories.Select(c => c.Name).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(SampleCatalogue.Products.Count, SampleCatalogue.Products.Select(p => p.Sku).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal(
            SampleCatalogue.Attributes.Count,
            SampleCatalogue.Attributes.Select(a => (a.CategoryName, a.Key)).Distinct().Count());
    }

    [Fact]
    public void Every_product_points_at_a_real_supplier_and_category_with_a_sensible_price()
    {
        var suppliers = SampleCatalogue.Suppliers.Select(s => s.Name).ToHashSet();
        var categories = SampleCatalogue.Categories.Select(c => c.Name).ToHashSet();

        foreach (var product in SampleCatalogue.Products)
        {
            Assert.Contains(product.SupplierName, suppliers);
            Assert.Contains(product.CategoryName, categories);
            Assert.True(product.UnitPriceCents > 0, $"{product.Sku} needs a positive price.");
            Assert.True(product.StockQuantity >= 0, $"{product.Sku} cannot have negative stock.");
        }

        foreach (var attribute in SampleCatalogue.Attributes)
        {
            Assert.Contains(attribute.CategoryName, categories);
        }
    }

    [Fact]
    public void Every_product_attribute_matches_its_category_definitions()
    {
        foreach (var product in SampleCatalogue.Products)
        {
            var definitions = SampleCatalogue.Attributes.Where(a => a.CategoryName == product.CategoryName).ToList();
            using var document = JsonDocument.Parse(product.AttributesJson);
            var values = document.RootElement.EnumerateObject().ToDictionary(p => p.Name, p => p.Value);

            // No attribute that the category does not define.
            foreach (var name in values.Keys)
            {
                Assert.True(definitions.Any(d => d.Key == name), $"{product.Sku}: '{name}' is not defined for {product.CategoryName}.");
            }

            foreach (var definition in definitions)
            {
                if (!values.TryGetValue(definition.Key, out var value))
                {
                    Assert.False(definition.IsRequired, $"{product.Sku}: required attribute '{definition.Key}' is missing.");
                    continue;
                }

                switch (definition.DataType)
                {
                    case AttributeDataType.Text:
                        Assert.Equal(JsonValueKind.String, value.ValueKind);
                        break;
                    case AttributeDataType.Number:
                        Assert.Equal(JsonValueKind.Number, value.ValueKind);
                        break;
                    case AttributeDataType.YesNo:
                        Assert.True(value.ValueKind is JsonValueKind.True or JsonValueKind.False, $"{product.Sku}: '{definition.Key}' must be true/false.");
                        break;
                    case AttributeDataType.Choice:
                        Assert.Equal(JsonValueKind.String, value.ValueKind);
                        Assert.Contains(value.GetString(), definition.AllowedValues!);
                        break;
                }
            }
        }
    }

    [Fact]
    public void Sample_text_fits_the_column_lengths_the_model_declares()
    {
        using var context = _db.CreateContext();

        void Check(Type entity, string property, IEnumerable<string> values)
        {
            var max = context.Model.FindEntityType(entity)!.FindProperty(property)!.GetMaxLength();
            Assert.NotNull(max);
            foreach (var value in values)
            {
                Assert.True(value.Length <= max, $"{entity.Name}.{property} '{value}' is longer than {max}.");
            }
        }

        Check(typeof(Supplier), nameof(Supplier.Name), SampleCatalogue.Suppliers.Select(s => s.Name));
        Check(typeof(ProductCategory), nameof(ProductCategory.Name), SampleCatalogue.Categories.Select(c => c.Name));
        Check(typeof(CategoryAttributeDefinition), nameof(CategoryAttributeDefinition.Key), SampleCatalogue.Attributes.Select(a => a.Key));
        Check(typeof(CategoryAttributeDefinition), nameof(CategoryAttributeDefinition.Label), SampleCatalogue.Attributes.Select(a => a.Label));
        Check(typeof(Product), nameof(Product.Sku), SampleCatalogue.Products.Select(p => p.Sku));
        Check(typeof(Product), nameof(Product.Name), SampleCatalogue.Products.Select(p => p.Name));
        Check(typeof(Product), nameof(Product.Description), SampleCatalogue.Products.Select(p => p.Description));
        Check(typeof(Product), nameof(Product.UnitOfMeasure), SampleCatalogue.Products.Select(p => p.UnitOfMeasure));
    }

    [Fact]
    public void The_catalogue_stays_multi_industry_and_no_single_industry_dominates()
    {
        // Automotive and healthcare are the rich demo datasets now, but the platform must stay generic.
        var total = SampleCatalogue.Products.Count;
        foreach (var industry in SampleIndustries.All.Where(i => i.HasDemoDataset))
        {
            var count = SampleCatalogue.Products.Count(p => industry.CategoryNames.Contains(p.CategoryName));
            Assert.True(count > 0, $"{industry.DisplayName} has no products.");
            Assert.True(count * 2 <= total, $"{industry.DisplayName} must stay at or under half of the catalogue.");
        }

        Assert.True(SampleCatalogue.Categories.Count >= 10);
    }

    [Fact]
    public void The_catalogue_shows_different_supplier_statuses_and_stock_situations()
    {
        Assert.Contains(SampleCatalogue.Suppliers, s => s.Status == SupplierComplianceStatus.Approved);
        Assert.Contains(SampleCatalogue.Suppliers, s => s.Status == SupplierComplianceStatus.Pending);
        Assert.Contains(SampleCatalogue.Suppliers, s => s.Status == SupplierComplianceStatus.Suspended);
        Assert.Contains(SampleCatalogue.Suppliers, s => s.Status == SupplierComplianceStatus.Blocked);
        Assert.Contains(SampleCatalogue.Products, p => !p.IsActive);
        Assert.Contains(SampleCatalogue.Products, p => p.TracksStock && p.StockQuantity == 0);
        Assert.Contains(SampleCatalogue.Products, p => !p.TracksStock);
    }
}
