using System.Text.Json;
using Procurement.Api.Agent;
using Procurement.Api.Catalogue;
using Procurement.Core.Domain.Enums;

namespace Procurement.Api.Tests.Agent;

/// <summary>An in-memory catalogue with a few fictional products, so the agent tests never need a database or a real model.</summary>
public sealed class FakeCatalogueQueries : ICatalogueQueries
{
    public const int SafetyCategoryId = 1;
    public const int OfficeCategoryId = 2;

    public int FailuresRemaining { get; set; }

    private static readonly SupplierRefDto Approved = new(1, "Northwind Safety Supplies", SupplierComplianceStatus.Approved);
    private static readonly SupplierRefDto Suspended = new(2, "Contoso Workwear", SupplierComplianceStatus.Suspended);
    private static readonly SupplierRefDto Pending = new(3, "Fabrikam Industrial", SupplierComplianceStatus.Pending);

    private static readonly CategoryRefDto Safety = new(SafetyCategoryId, "Safety & PPE");
    private static readonly CategoryRefDto Office = new(OfficeCategoryId, "Office Supplies");

    private static ProductDto P(int id, string name, CategoryRefDto c, SupplierRefDto s, long price, bool tracks, int? stock, bool active = true) =>
        new(id, $"SKU-{id}", name, $"{name} description", c, s, "each", price, "NZD", tracks, stock, active, JsonDocument.Parse("{}").RootElement.Clone(), DateTime.UtcNow);

    public static IReadOnlyList<ProductDto> Products { get; } = new[]
    {
        P(1, "Safety Helmet Yellow", Safety, Approved, 2500, true, 100),
        P(2, "Safety Helmet White", Safety, Suspended, 1800, true, 100),
        P(3, "Safety Helmet Pro", Safety, Pending, 1500, true, 100),
        P(4, "Safety Gloves", Safety, Approved, 900, true, 5),
        P(5, "Notepad A4", Office, Approved, 400, false, null),
        P(6, "Retired Helmet", Safety, Approved, 700, true, 100, active: false),
    };

    private void MaybeFail()
    {
        if (FailuresRemaining > 0)
        {
            FailuresRemaining--;
            throw new InvalidOperationException("simulated database failure with secret details");
        }
    }

    public Task<IReadOnlyList<SupplierDto>> GetSuppliersAsync(CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<SupplierDto?> GetSupplierAsync(int id, CancellationToken cancellationToken)
    {
        MaybeFail();
        var s = Products.Select(p => p.Supplier).FirstOrDefault(x => x.Id == id);
        return Task.FromResult(s is null ? null : new SupplierDto(s.Id, s.Name, s.ComplianceStatus, DateTime.UtcNow, 1));
    }

    public Task<IReadOnlyList<CategoryDto>> GetCategoriesAsync(CancellationToken cancellationToken)
    {
        MaybeFail();
        IReadOnlyList<CategoryDto> list = new[]
        {
            new CategoryDto(Safety.Id, Safety.Name, null, Products.Count(p => p.Category.Id == Safety.Id), Array.Empty<AttributeDefinitionDto>()),
            new CategoryDto(Office.Id, Office.Name, null, Products.Count(p => p.Category.Id == Office.Id), Array.Empty<AttributeDefinitionDto>()),
        };
        return Task.FromResult(list);
    }

    public Task<CategoryDto?> GetCategoryAsync(int id, CancellationToken cancellationToken) => throw new NotSupportedException();

    public Task<IReadOnlyList<ProductDto>> GetProductsAsync(ProductFilter filter, CancellationToken cancellationToken)
    {
        MaybeFail();
        IReadOnlyList<ProductDto> list = Products
            .Where(p => filter.CategoryId is null || p.Category.Id == filter.CategoryId)
            .Where(p => filter.SupplierId is null || p.Supplier.Id == filter.SupplierId)
            .Where(p => filter.IsActive is null || p.IsActive == filter.IsActive)
            .ToList();
        return Task.FromResult(list);
    }

    public Task<ProductDto?> GetProductAsync(int id, CancellationToken cancellationToken)
    {
        MaybeFail();
        return Task.FromResult(Products.FirstOrDefault(p => p.Id == id));
    }
}

/// <summary>A language model replaced by plain delegates. No network, no key.</summary>
public sealed class ScriptedModel : IProcurementModel
{
    public string? ConfigurationProblem { get; set; }

    public int NormalizeCalls { get; private set; }

    public int AnswerCalls { get; private set; }

    public Func<AnswerInput, AnswerDraft> Answer { get; set; } = _ => new AnswerDraft { Answer = "Here is what was recorded." };

    public int SearchCalls { get; private set; }

    public int SelectCalls { get; private set; }

    public Func<NormalizationInput, NormalizedRequestDraft> Normalize { get; set; } = _ => new NormalizedRequestDraft
    {
        ItemDescription = "safety helmets",
        Quantity = 40,
    };

    public Func<SearchInput, CatalogueToolbox, Task> Search { get; set; } = (_, tools) => tools.SearchProductsAsync("helmet");

    public Func<SelectionInput, SelectionDraft> Select { get; set; } = input => new SelectionDraft
    {
        SelectedProductIds = input.Candidates.Select(c => c.Id).Take(1).ToList(),
        Rationale = "Cheapest-looking approved option.",
    };

    public Task<NormalizedRequestDraft> NormalizeAsync(NormalizationInput input, CancellationToken cancellationToken)
    {
        NormalizeCalls++;
        return Task.FromResult(Normalize(input));
    }

    public Task<AnswerDraft> AnswerAsync(AnswerInput input, CancellationToken cancellationToken)
    {
        AnswerCalls++;
        return Task.FromResult(Answer(input));
    }

    public Task<PlanDraft> PlanAsync(PlanningInput input, CancellationToken cancellationToken) =>
        Task.FromResult(new PlanDraft { Steps = { new PlanStepDraft { Kind = "SearchCatalogue", Description = "Search." }, new PlanStepDraft { Kind = "PlaceOrder", Description = "Not allowed." } } });

    public async Task SearchCatalogueAsync(SearchInput input, CatalogueToolbox tools, CancellationToken cancellationToken)
    {
        SearchCalls++;
        await Search(input, tools);
    }

    public Task<SelectionDraft> SelectAsync(SelectionInput input, CancellationToken cancellationToken)
    {
        SelectCalls++;
        return Task.FromResult(Select(input));
    }
}
