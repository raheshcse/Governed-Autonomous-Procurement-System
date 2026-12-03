using Procurement.Api.Agent;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Tests.Agent;

public class CatalogueToolboxTests
{
    private static readonly IndustryOption General = SampleIndustries.All.First(i => i.Code == "general");
    private static readonly IndustryOption Healthcare = SampleIndustries.All.First(i => i.Code == "healthcare");

    private static CatalogueToolbox Toolbox(FakeCatalogueQueries? queries = null, IndustryOption? industry = null, int maxCalls = 12) =>
        new(queries ?? new FakeCatalogueQueries(), industry ?? General, maxCalls);

    [Fact]
    public async Task Search_finds_matching_products_and_records_them_as_seen()
    {
        var tools = Toolbox();
        var result = await tools.SearchProductsAsync("safety helmets");

        Assert.True(result.Ok);
        Assert.Equal(new[] { 1, 2, 3, 6 }, result.Data!.Select(p => p.Id).OrderBy(i => i));
        Assert.Equal(4, tools.SeenProducts.Count);
    }

    [Fact]
    public async Task Search_reports_supplier_status_so_blocked_suppliers_are_visible()
    {
        var result = await Toolbox().SearchProductsAsync("helmet");
        Assert.Contains(result.Data!, p => p.Id == 2 && p.SupplierStatus == "Suspended");
        Assert.Contains(result.Data!, p => p.Id == 3 && p.SupplierStatus == "Pending");
    }

    [Theory]
    [InlineData(0)]
    [InlineData(26)]
    public async Task Invalid_max_results_is_rejected(int max)
    {
        var result = await Toolbox().SearchProductsAsync("x", maxResults: max);
        Assert.False(result.Ok);
        Assert.Equal("invalid_input", result.ErrorCode);
    }

    [Fact]
    public async Task Overlong_query_and_bad_ids_are_rejected()
    {
        var tools = Toolbox();
        Assert.Equal("invalid_input", (await tools.SearchProductsAsync(new string('a', 101))).ErrorCode);
        Assert.Equal("invalid_input", (await tools.GetProductDetailsAsync(0)).ErrorCode);
        Assert.Equal("invalid_input", (await tools.GetSupplierDetailsAsync(-1)).ErrorCode);
    }

    [Fact]
    public async Task Missing_records_return_not_found()
    {
        var tools = Toolbox();
        Assert.Equal("not_found", (await tools.GetProductDetailsAsync(999)).ErrorCode);
        Assert.Equal("not_found", (await tools.GetSupplierDetailsAsync(999)).ErrorCode);
    }

    [Fact]
    public async Task Tools_cannot_see_outside_the_selected_industry()
    {
        var tools = Toolbox(industry: Healthcare); // the fake catalogue has no healthcare categories

        Assert.Empty((await tools.SearchProductsAsync("helmet")).Data!);
        Assert.Equal("out_of_scope", (await tools.GetProductDetailsAsync(1)).ErrorCode);
        Assert.Equal("out_of_scope", (await tools.SearchProductsAsync("x", categoryId: FakeCatalogueQueries.SafetyCategoryId)).ErrorCode);
        Assert.Equal("out_of_scope", (await tools.GetSupplierDetailsAsync(1)).ErrorCode);
    }

    [Fact]
    public async Task Details_supplier_and_category_tools_return_typed_results()
    {
        var tools = Toolbox();

        var product = await tools.GetProductDetailsAsync(1);
        Assert.Equal("Safety Helmet Yellow", product.Data!.Product.Name);

        var supplier = await tools.GetSupplierDetailsAsync(2);
        Assert.Equal("Suspended", supplier.Data!.ComplianceStatus);

        Assert.Equal(2, (await tools.GetCategoriesAsync()).Data!.Count);

        var overview = await tools.GetIndustryCatalogueAsync();
        Assert.Equal(3, overview.Data!.Suppliers.Count);

        Assert.Equal(3, (await tools.SearchSuppliersAsync()).Data!.Count);
        Assert.Single((await tools.SearchSuppliersAsync("northwind")).Data!);
    }

    [Fact]
    public async Task A_failing_catalogue_never_throws_and_leaks_nothing()
    {
        var queries = new FakeCatalogueQueries { FailuresRemaining = 1 };
        var tools = Toolbox(queries);

        var first = await tools.SearchProductsAsync("helmet");
        Assert.False(first.Ok);
        Assert.Equal("unavailable", first.ErrorCode);
        Assert.DoesNotContain("secret", first.Message);
        Assert.Equal(1, tools.ToolErrorCount);

        Assert.True((await tools.SearchProductsAsync("helmet")).Ok); // recovered
    }

    [Fact]
    public async Task The_call_budget_is_enforced()
    {
        var tools = Toolbox(maxCalls: 2);
        await tools.GetCategoriesAsync();
        await tools.GetCategoriesAsync();

        var third = await tools.GetCategoriesAsync();

        Assert.False(third.Ok);
        Assert.Equal("limit_exceeded", third.ErrorCode);
    }

    [Fact]
    public void The_toolbox_has_no_generic_or_writing_capabilities()
    {
        var methods = typeof(CatalogueToolbox).GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly)
            .Where(m => m.ReturnType.IsGenericType && m.ReturnType.GetGenericTypeDefinition() == typeof(Task<>))
            .ToList();

        Assert.Equal(6, methods.Count);
        Assert.All(methods, m =>
        {
            Assert.StartsWith(m.Name.StartsWith("Get") ? "Get" : "Search", m.Name); // only Get*/Search*: read-only verbs
            Assert.DoesNotContain(m.GetParameters(), p => p.Name is "sql" or "path" or "url" or "command");
        });
    }
}
