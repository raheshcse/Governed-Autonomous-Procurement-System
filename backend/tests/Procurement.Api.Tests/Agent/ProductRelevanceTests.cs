using System.Text.Json;
using Procurement.Api.Agent;
using Procurement.Api.Catalogue;
using Procurement.Core.Domain.Enums;

// MAF also defines a RunStatus; this alias makes the application enum the one used in this file.
using RunStatus = Procurement.Api.Agent.RunStatus;

namespace Procurement.Api.Tests.Agent;

/// <summary>
/// Regression tests for the Phase 5 audit defect "office chairs request returned a stapler".
/// Root cause: products the agent merely SAW were validated only for price, supplier and stock, so any cheap product could win.
/// These tests run the real MAF workflow against small fictional catalogues.
/// </summary>
public class ProductRelevanceTests
{
    private static readonly ProcurementAgentOptions Options = new() { MaxRetries = 2, MaxWorkflowSteps = 30, MaxToolCalls = 12 };

    // ---------------------------------------------------------------- the matching rule on its own

    [Theory]
    [InlineData("office chairs", "Heavy-duty stapler", false)]
    [InlineData("office chairs", "Ergonomic office chair", true)]
    [InlineData("office chairs", "Executive Chair Black", true)]
    [InlineData("laptops", "Business laptop, 14-inch, 16 GB RAM", true)]
    [InlineData("laptops", "Laptop bag", false)]
    [InlineData("laptops", "Laptop charger 65W", false)]
    [InlineData("laptops", "Wireless mouse", false)]
    [InlineData("brake pads", "Front brake pads, set of 4", true)]
    [InlineData("brake pads", "Workshop paper towels", false)]
    [InlineData("safety helmets", "Safety Helmet Yellow", true)]
    [InlineData("safety helmets", "Safety Gloves", false)]
    public void Relevance_compares_what_was_asked_with_what_the_product_is(string wanted, string productName, bool expected)
    {
        var result = ProductRelevance.Evaluate(wanted, productName, $"{productName} description", "Any Category");
        Assert.Equal(expected, result.IsRelevant);
    }

    [Fact]
    public void A_supplier_name_or_category_word_cannot_make_a_product_relevant()
    {
        // The product's own name says it is a stapler. "Office" appearing in its category or supplier must not matter.
        var result = ProductRelevance.Evaluate("office chairs", "Heavy-duty stapler", "Desktop stapler. Sold by Pacific Office Supplies.", "Office Supplies");
        Assert.False(result.IsRelevant);
    }

    [Fact]
    public void A_request_with_no_product_words_matches_nothing()
    {
        Assert.False(ProductRelevance.Evaluate("   ", "Safety Helmet Yellow", "d", "c").IsRelevant);
        Assert.False(ProductRelevance.Evaluate(null, "Safety Helmet Yellow", "d", "c").IsRelevant);
    }

    [Fact]
    public void Relevance_is_part_of_backend_validation_and_cannot_be_overridden_by_a_cheap_price()
    {
        var stapler = new ProductSummary(1, "S", "Heavy-duty stapler", 1, "Office Supplies", 1, "Northwind", "Approved", "each", 1, "NZD", false, null, true);
        var request = NormalizedRequest.Empty with { ItemDescription = "office chairs", Quantity = 1, BudgetCents = 300000, Currency = "NZD" };

        var offer = ProposalValidator.Evaluate(stapler, request, "Desktop stapler");

        Assert.False(offer.PassedValidation);
        Assert.Contains(offer.Checks, c => c.Code == "relevance" && c.Status == ValidationStatus.Failed);
        Assert.Contains(offer.Checks, c => c.Code == "budget" && c.Status == ValidationStatus.Passed); // cheap, approved, in budget - and still rejected
    }

    // ---------------------------------------------------------------- the full MAF workflow

    [Fact]
    public async Task Requesting_office_chairs_never_returns_a_stapler_even_when_the_model_picks_it()
    {
        var catalogue = new TinyCatalogue(
            Product(1, "Heavy-duty stapler", "Desktop stapler", Office, Approved, 2490),
            Product(2, "Ergonomic office chair", "Adjustable mesh chair", Office, Approved, 28900),
            Product(3, "Notepad A4", "Lined notepad", Office, Approved, 400));
        var model = new ScriptedModel
        {
            Normalize = _ => new NormalizedRequestDraft { ItemDescription = "office chairs", Quantity = 10, BudgetAmount = 3000m, Currency = "NZD" },
            Search = ListEverything,
            Select = _ => new SelectionDraft { SelectedProductIds = { 1 }, Rationale = "Cheapest." }, // a bad model answer: the stapler
        };

        var result = await Run(catalogue, model, "Recommend 10 office chairs under NZD 3000.");

        Assert.Equal(RunStatus.ProposalReady, result.Status);
        Assert.Equal(2, result.Proposal!.Recommended.ProductId);
        Assert.Equal(28900L * 10, result.Proposal.Recommended.TotalCents); // 289000 <= 300000 budget
        Assert.DoesNotContain(result.Proposal.Alternatives, o => o.ProductId is 1 or 3);
        Assert.Contains(result.RejectedCandidates, o => o.ProductId == 1 && o.Checks.Any(c => c.Code == "relevance" && c.Status == ValidationStatus.Failed));
        Assert.False(result.PurchaseOrderCreated);
    }

    [Fact]
    public async Task A_cheap_irrelevant_product_cannot_win_the_cheapest_fallback()
    {
        // The model never produces a usable ranking, so the backend falls back to "cheapest validated". The stapler is cheaper but irrelevant.
        var catalogue = new TinyCatalogue(
            Product(1, "Heavy-duty stapler", "Desktop stapler", Office, Approved, 100),
            Product(2, "Ergonomic office chair", "Adjustable chair", Office, Approved, 28900),
            Product(3, "Basic office chair", "Plain chair", Office, Approved, 15900));
        var model = new ScriptedModel
        {
            Normalize = _ => new NormalizedRequestDraft { ItemDescription = "office chairs", Quantity = 2 },
            Search = ListEverything,
            Select = _ => new SelectionDraft(), // no ids at all
        };

        var result = await Run(catalogue, model, "I need 2 office chairs");

        Assert.Equal(RunStatus.ProposalReady, result.Status);
        Assert.Equal(3, result.Proposal!.Recommended.ProductId); // the cheapest CHAIR
        Assert.Contains(result.Warnings, w => w.Contains("cheapest validated"));
    }

    [Fact]
    public async Task When_nothing_relevant_exists_the_agent_honestly_reports_no_suitable_match()
    {
        var catalogue = new TinyCatalogue(
            Product(1, "Heavy-duty stapler", "Desktop stapler", Office, Approved, 2490),
            Product(2, "Notepad A4", "Lined notepad", Office, Approved, 400));
        var model = new ScriptedModel
        {
            Normalize = _ => new NormalizedRequestDraft { ItemDescription = "office chairs", Quantity = 10, BudgetAmount = 3000m, Currency = "NZD" },
            Search = ListEverything,
        };

        var result = await Run(catalogue, model, "Recommend 10 office chairs under NZD 3000.");

        Assert.Equal(RunStatus.NoEligibleCandidates, result.Status);
        Assert.Null(result.Proposal);
        Assert.Contains("suitable match", result.Message);
        Assert.Equal(0, model.SelectCalls); // nothing was ever offered for selection
        Assert.Equal(Options.MaxRetries + 1, model.SearchCalls); // still bounded
        Assert.False(result.PurchaseOrderCreated);
    }

    [Fact]
    public async Task Requesting_laptops_does_not_return_accessories()
    {
        var catalogue = new TinyCatalogue(
            Product(1, "Laptop bag", "Padded bag for laptops", It, Approved, 4900),
            Product(2, "Laptop charger 65W", "Charger for laptops", It, Approved, 5900),
            Product(3, "Wireless mouse", "Mouse for laptops", It, Approved, 2900),
            Product(4, "Business laptop, 14-inch, 16 GB RAM", "Lightweight business laptop", It, Approved, 189900));
        var model = new ScriptedModel
        {
            Normalize = _ => new NormalizedRequestDraft { ItemDescription = "laptops", Quantity = 5 },
            Search = ListEverything,
            Select = _ => new SelectionDraft { SelectedProductIds = { 1, 2, 3 } }, // the model is wrong again
        };

        var result = await Run(catalogue, model, "I need 5 laptops");

        Assert.Equal(RunStatus.ProposalReady, result.Status);
        Assert.Equal(4, result.Proposal!.Recommended.ProductId);
        Assert.Empty(result.Proposal.Alternatives);
        Assert.Equal(3, result.RejectedCandidates.Count(o => o.Checks.Any(c => c.Code == "relevance" && c.Status == ValidationStatus.Failed)));
    }

    [Fact]
    public async Task Requesting_automotive_equipment_does_not_return_unrelated_workshop_supplies()
    {
        var catalogue = new TinyCatalogue(
            Product(1, "Workshop paper towels", "Roll of towels", WorkshopConsumables, Approved, 300),
            Product(2, "Front brake pads, set of 4", "Brake pads for light vehicles", VehicleParts, Approved, 8900));
        var model = new ScriptedModel
        {
            Normalize = _ => new NormalizedRequestDraft { ItemDescription = "brake pads", Quantity = 4 },
            Search = ListEverything,
            Select = _ => new SelectionDraft { SelectedProductIds = { 1 } },
        };

        var result = await Run(catalogue, model, "I need 4 sets of brake pads", industry: "automotive-logistics");

        Assert.Equal(RunStatus.ProposalReady, result.Status);
        Assert.Equal(2, result.Proposal!.Recommended.ProductId);
        Assert.Equal(8900L * 4, result.Proposal.Recommended.TotalCents);
    }

    [Fact]
    public async Task A_relevant_product_that_fails_commercial_checks_is_still_rejected_for_the_right_reason()
    {
        var catalogue = new TinyCatalogue(
            Product(1, "Ergonomic office chair", "Adjustable chair", Office, Suspended, 100),
            Product(2, "Heavy-duty stapler", "Desktop stapler", Office, Approved, 100));
        var model = new ScriptedModel
        {
            Normalize = _ => new NormalizedRequestDraft { ItemDescription = "office chairs", Quantity = 1 },
            Search = ListEverything,
        };

        var result = await Run(catalogue, model, "I need 1 office chair");

        Assert.Equal(RunStatus.NoEligibleCandidates, result.Status);
        Assert.Null(result.Proposal); // a suspended chair is not replaced by an approved stapler
        Assert.Contains(result.RejectedCandidates, o => o.ProductId == 1 && o.Checks.Any(c => c.Code == "supplier_eligible" && c.Status == ValidationStatus.Failed));
    }

    // ---------------------------------------------------------------- helpers

    private static Task ListEverything(SearchInput _, CatalogueToolbox tools) => tools.SearchProductsAsync(null, null, null, 25);

    private static async Task<ProcurementRunResponse> Run(TinyCatalogue catalogue, ScriptedModel model, string message, string industry = "general")
    {
        var service = new ProcurementRunService(catalogue, model, Options, new InMemoryConversationContextStore());
        return await service.RunAsync(new ProcurementRunRequest { Message = message, IndustryCode = industry }, default);
    }

    private static readonly SupplierRefDto Approved = new(1, "Northwind Office Supplies", SupplierComplianceStatus.Approved);
    private static readonly SupplierRefDto Suspended = new(2, "Contoso Furniture", SupplierComplianceStatus.Suspended);

    private static readonly CategoryRefDto Office = new(1, "Office Supplies");
    private static readonly CategoryRefDto It = new(2, "IT Equipment");
    private static readonly CategoryRefDto VehicleParts = new(3, Procurement.Infrastructure.Seeding.SampleCatalogue.VehiclePartsCategory);
    private static readonly CategoryRefDto WorkshopConsumables = new(4, Procurement.Infrastructure.Seeding.SampleCatalogue.WorkshopConsumablesCategory);

    private static ProductDto Product(int id, string name, string description, CategoryRefDto category, SupplierRefDto supplier, long price) =>
        new(id, $"SKU-{id}", name, description, category, supplier, "each", price, "NZD", false, null, true, JsonDocument.Parse("{}").RootElement.Clone(), DateTime.UtcNow);

    /// <summary>A tiny read-only catalogue for one test. Same interface the real agent uses; no database.</summary>
    private sealed class TinyCatalogue : ICatalogueQueries
    {
        private static readonly CategoryRefDto[] AllCategories = { Office, It, VehicleParts, WorkshopConsumables };
        private readonly IReadOnlyList<ProductDto> _products;

        public TinyCatalogue(params ProductDto[] products) => _products = products;

        public Task<IReadOnlyList<SupplierDto>> GetSuppliersAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<SupplierDto?> GetSupplierAsync(int id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken)
        {
            IReadOnlyList<CategoryDto> list = AllCategories
                .Select(c => new CategoryDto(c.Id, c.Name, null, _products.Count(p => p.Category.Id == c.Id), Array.Empty<AttributeDefinitionDto>()))
                .ToList();
            return Task.FromResult(list);
        }

        public Task<CategoryDto?> GetCategoryAsync(int id, CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<IReadOnlyList<ProductDto>> GetProductsAsync(ProductFilter filter, CancellationToken cancellationToken)
        {
            IReadOnlyList<ProductDto> list = _products
                .Where(p => filter.CategoryId is null || p.Category.Id == filter.CategoryId)
                .Where(p => filter.SupplierId is null || p.Supplier.Id == filter.SupplierId)
                .ToList();
            return Task.FromResult(list);
        }

        public Task<ProductDto?> GetProductAsync(int id, CancellationToken cancellationToken) => Task.FromResult(_products.FirstOrDefault(p => p.Id == id));
    }
}
