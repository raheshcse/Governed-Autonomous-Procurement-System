using System.Collections.Concurrent;
using System.ComponentModel;
using System.Text.Json;
using Procurement.Api.Catalogue;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Agent;

// ---- Typed tool inputs/outputs. Plain records: no EF entities, nothing writable. ----

public sealed record ToolResult<T>(bool Ok, string? ErrorCode, string? Message, T? Data)
{
    public static ToolResult<T> Success(T data, string? message = null) => new(true, null, message, data);

    public static ToolResult<T> Failure(string code, string message) => new(false, code, message, default);
}

public sealed record ProductSummary(
    int Id,
    string Sku,
    string Name,
    int CategoryId,
    string Category,
    int SupplierId,
    string Supplier,
    string SupplierStatus,
    string UnitOfMeasure,
    long UnitPriceCents,
    string Currency,
    bool TracksStock,
    int? StockQuantity,
    bool IsActive);

public sealed record ProductDetails(ProductSummary Product, string Description, JsonElement Attributes);

public sealed record SupplierSummary(int Id, string Name, string ComplianceStatus, int ProductsInIndustry);

public sealed record CategorySummary(int Id, string Name, int ProductCount);

public sealed record IndustryOverview(
    string IndustryCode,
    string IndustryName,
    int ProductCount,
    IReadOnlyList<CategorySummary> Categories,
    IReadOnlyList<SupplierSummary> Suppliers);

/// <summary>
/// The ONLY door between the agent and the catalogue. Every method is read-only, validates its input, only sees the
/// selected industry's categories, never throws to the caller, and counts against a per-run call limit. It reads through
/// <see cref="ICatalogueQueries"/>, the same service the public catalogue API uses: no DbContext, no SQL, no files, no HTTP.
/// One instance is created per procurement run.
/// </summary>
public sealed class CatalogueToolbox
{
    public const int MaxQueryLength = 100;
    public const int MaxResultsLimit = 25;

    private readonly ICatalogueQueries _queries;
    private readonly IndustryOption _industry;
    private readonly int _maxToolCalls;
    private readonly ConcurrentDictionary<int, ProductSummary> _seen = new();
    private readonly ConcurrentDictionary<int, string> _descriptions = new();
    private readonly object _gate = new();
    private Task<Scope>? _scope;
    private int _calls;
    private int _errors;

    public CatalogueToolbox(ICatalogueQueries queries, IndustryOption industry, int maxToolCalls)
    {
        _queries = queries;
        _industry = industry;
        _maxToolCalls = maxToolCalls;
    }

    /// <summary>Every product the agent has seen through a tool in this run. Candidates come from here, never from model text.</summary>
    public IReadOnlyList<ProductSummary> SeenProducts => _seen.Values.OrderBy(p => p.Id).ToList();

    /// <summary>The catalogue description of a product the agent has seen (empty if unknown). Used by the backend relevance check.</summary>
    public string DescriptionOf(int productId) => _descriptions.TryGetValue(productId, out var d) ? d : string.Empty;

    public int ToolCallCount => Volatile.Read(ref _calls);

    public int ToolErrorCount => Volatile.Read(ref _errors);

    private sealed record Scope(IReadOnlyDictionary<int, CategoryDto> Categories);

    // ---------------------------------------------------------------- tools

    [Description("Lists the product categories of the selected industry, with product counts.")]
    public Task<ToolResult<IReadOnlyList<CategorySummary>>> GetCategoriesAsync(CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyList<CategorySummary>>(cancellationToken, scope =>
            Task.FromResult(ToolResult<IReadOnlyList<CategorySummary>>.Success(
                scope.Categories.Values.OrderBy(c => c.Name).Select(c => new CategorySummary(c.Id, c.Name, c.ProductCount)).ToList())));

    [Description("Gives an overview of the selected industry's catalogue: its categories and the suppliers that supply them, with their compliance status.")]
    public Task<ToolResult<IndustryOverview>> GetIndustryCatalogueAsync(CancellationToken cancellationToken = default) =>
        RunAsync<IndustryOverview>(cancellationToken, async scope =>
        {
            var products = await InScopeProductsAsync(scope, null, null, cancellationToken);
            var suppliers = products
                .GroupBy(p => p.Supplier)
                .Select(g => new SupplierSummary(g.Key.Id, g.Key.Name, g.Key.ComplianceStatus.ToString(), g.Count()))
                .OrderBy(s => s.Name)
                .ToList();
            var categories = scope.Categories.Values.OrderBy(c => c.Name).Select(c => new CategorySummary(c.Id, c.Name, c.ProductCount)).ToList();
            return ToolResult<IndustryOverview>.Success(new IndustryOverview(_industry.Code, _industry.DisplayName, products.Count, categories, suppliers));
        });

    [Description("Searches the selected industry's products. All search words must match the product name, SKU, description, category or supplier. Returns price, supplier and stock facts only.")]
    public Task<ToolResult<IReadOnlyList<ProductSummary>>> SearchProductsAsync(
        [Description("Search words, for example 'safety helmet'. Leave empty to list products.")] string? query = null,
        [Description("Optional category id from get_categories.")] int? categoryId = null,
        [Description("Optional supplier id.")] int? supplierId = null,
        [Description("Maximum results, 1 to 25.")] int maxResults = 10,
        CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyList<ProductSummary>>(cancellationToken, async scope =>
        {
            if (query is { Length: > MaxQueryLength })
            {
                return ToolResult<IReadOnlyList<ProductSummary>>.Failure("invalid_input", $"query must be at most {MaxQueryLength} characters.");
            }

            if (maxResults is < 1 or > MaxResultsLimit)
            {
                return ToolResult<IReadOnlyList<ProductSummary>>.Failure("invalid_input", $"maxResults must be between 1 and {MaxResultsLimit}.");
            }

            if (categoryId is < 1 || supplierId is < 1)
            {
                return ToolResult<IReadOnlyList<ProductSummary>>.Failure("invalid_input", "categoryId and supplierId must be 1 or more.");
            }

            if (categoryId is { } cid && !scope.Categories.ContainsKey(cid))
            {
                return ToolResult<IReadOnlyList<ProductSummary>>.Failure("out_of_scope", "That category is not part of the selected industry.");
            }

            var tokens = ProductSearch.Tokens(query);
            var products = await InScopeProductsAsync(scope, categoryId, supplierId, cancellationToken);
            var matches = products
                .Where(p => ProductSearch.Matches(p, tokens))
                .OrderBy(p => p.Name)
                .ThenBy(p => p.Id)
                .Take(maxResults)
                .ToList();
            var summaries = matches.Select(ToSummary).ToList();

            foreach (var product in matches)
            {
                _seen[product.Id] = ToSummary(product);
                _descriptions[product.Id] = product.Description;
            }

            return ToolResult<IReadOnlyList<ProductSummary>>.Success(summaries, summaries.Count == 0 ? "No matching products." : null);
        });

    [Description("Gets one product's details, including its description and attributes.")]
    public Task<ToolResult<ProductDetails>> GetProductDetailsAsync(
        [Description("The catalogue product id.")] int productId,
        CancellationToken cancellationToken = default) =>
        RunAsync<ProductDetails>(cancellationToken, async scope =>
        {
            if (productId < 1)
            {
                return ToolResult<ProductDetails>.Failure("invalid_input", "productId must be 1 or more.");
            }

            var product = await _queries.GetProductAsync(productId, cancellationToken);
            if (product is null)
            {
                return ToolResult<ProductDetails>.Failure("not_found", "No product with that id exists.");
            }

            if (!scope.Categories.ContainsKey(product.Category.Id))
            {
                return ToolResult<ProductDetails>.Failure("out_of_scope", "That product is not part of the selected industry.");
            }

            var summary = ToSummary(product);
            _seen[summary.Id] = summary;
            _descriptions[summary.Id] = product.Description;
            return ToolResult<ProductDetails>.Success(new ProductDetails(summary, product.Description, product.Attributes));
        });

    [Description("Searches the suppliers that supply the selected industry's products. Returns their compliance status.")]
    public Task<ToolResult<IReadOnlyList<SupplierSummary>>> SearchSuppliersAsync(
        [Description("Words from the supplier name. Leave empty to list suppliers.")] string? query = null,
        [Description("Maximum results, 1 to 25.")] int maxResults = 10,
        CancellationToken cancellationToken = default) =>
        RunAsync<IReadOnlyList<SupplierSummary>>(cancellationToken, async scope =>
        {
            if (query is { Length: > MaxQueryLength })
            {
                return ToolResult<IReadOnlyList<SupplierSummary>>.Failure("invalid_input", $"query must be at most {MaxQueryLength} characters.");
            }

            if (maxResults is < 1 or > MaxResultsLimit)
            {
                return ToolResult<IReadOnlyList<SupplierSummary>>.Failure("invalid_input", $"maxResults must be between 1 and {MaxResultsLimit}.");
            }

            var tokens = ProductSearch.Tokens(query);
            var products = await InScopeProductsAsync(scope, null, null, cancellationToken);
            var suppliers = products
                .GroupBy(p => p.Supplier)
                .Where(g => ProductSearch.MatchesName(g.Key.Name, tokens))
                .Select(g => new SupplierSummary(g.Key.Id, g.Key.Name, g.Key.ComplianceStatus.ToString(), g.Count()))
                .OrderBy(s => s.Name)
                .Take(maxResults)
                .ToList();
            return ToolResult<IReadOnlyList<SupplierSummary>>.Success(suppliers, suppliers.Count == 0 ? "No matching suppliers." : null);
        });

    [Description("Gets one supplier's compliance status and how many products it supplies in the selected industry.")]
    public Task<ToolResult<SupplierSummary>> GetSupplierDetailsAsync(
        [Description("The catalogue supplier id.")] int supplierId,
        CancellationToken cancellationToken = default) =>
        RunAsync<SupplierSummary>(cancellationToken, async scope =>
        {
            if (supplierId < 1)
            {
                return ToolResult<SupplierSummary>.Failure("invalid_input", "supplierId must be 1 or more.");
            }

            var supplier = await _queries.GetSupplierAsync(supplierId, cancellationToken);
            if (supplier is null)
            {
                return ToolResult<SupplierSummary>.Failure("not_found", "No supplier with that id exists.");
            }

            var inIndustry = (await InScopeProductsAsync(scope, null, supplierId, cancellationToken)).Count;
            if (inIndustry == 0)
            {
                return ToolResult<SupplierSummary>.Failure("out_of_scope", "That supplier supplies no products in the selected industry.");
            }

            return ToolResult<SupplierSummary>.Success(new SupplierSummary(supplier.Id, supplier.Name, supplier.ComplianceStatus.ToString(), inIndustry));
        });

    // ---------------------------------------------------------------- helpers

    private async Task<IReadOnlyList<ProductDto>> InScopeProductsAsync(Scope scope, int? categoryId, int? supplierId, CancellationToken cancellationToken)
    {
        var all = await _queries.GetProductsAsync(new ProductFilter(categoryId, supplierId, null), cancellationToken);
        return all.Where(p => scope.Categories.ContainsKey(p.Category.Id)).ToList();
    }

    private static ProductSummary ToSummary(ProductDto p) =>
        new(p.Id, p.Sku, p.Name, p.Category.Id, p.Category.Name, p.Supplier.Id, p.Supplier.Name, p.Supplier.ComplianceStatus.ToString(),
            p.UnitOfMeasure, p.UnitPriceCents, p.Currency, p.TracksStock, p.StockQuantity, p.IsActive);

    /// <summary>Counts the call, enforces the limit, and turns every failure into a result the model can read. Never throws (except cancellation).</summary>
    private async Task<ToolResult<T>> RunAsync<T>(CancellationToken cancellationToken, Func<Scope, Task<ToolResult<T>>> body)
    {
        if (Interlocked.Increment(ref _calls) > _maxToolCalls)
        {
            return ToolResult<T>.Failure("limit_exceeded", "The tool-call limit for this run has been reached. Stop searching and continue with what you have.");
        }

        try
        {
            var scope = await ScopeAsync(cancellationToken);
            return await body(scope);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // The exception text is deliberately not passed on: it could contain internals.
            Interlocked.Increment(ref _errors);
            return ToolResult<T>.Failure("unavailable", "The catalogue is temporarily unavailable. You may try this call once more.");
        }
    }

    private async Task<Scope> ScopeAsync(CancellationToken cancellationToken)
    {
        Task<Scope> task;
        lock (_gate)
        {
            task = _scope ??= LoadScopeAsync(cancellationToken);
        }

        try
        {
            return await task;
        }
        catch
        {
            lock (_gate)
            {
                if (ReferenceEquals(_scope, task))
                {
                    _scope = null;
                }
            }

            throw;
        }
    }

    private async Task<Scope> LoadScopeAsync(CancellationToken cancellationToken)
    {
        var names = new HashSet<string>(_industry.CategoryNames, StringComparer.OrdinalIgnoreCase);
        var categories = await _queries.GetCategoriesAsync(cancellationToken);
        return new Scope(categories.Where(c => names.Contains(c.Name)).ToDictionary(c => c.Id));
    }
}
