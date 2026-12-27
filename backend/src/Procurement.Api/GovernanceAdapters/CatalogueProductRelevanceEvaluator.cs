using Procurement.Api.Agent;
using Procurement.Api.Catalogue;
using Procurement.Governance.Models;
using Procurement.Governance.Providers;

namespace Procurement.Api.GovernanceAdapters;

/// <summary>
/// The API-side adapter for INV-02 (product relevance). Governance owns the <see cref="IProductRelevanceEvaluator"/> contract but cannot
/// reference the API, where the Phase 5 <see cref="ProductRelevance"/> rules live. This adapter closes that gap without duplicating or moving
/// any rule: it reads the AUTHORITATIVE product facts (name, description, category) from the catalogue, never from the AI's proposal, and passes them,
/// with the original request item, to the existing <see cref="ProductRelevance.Evaluate"/>. The verdict is returned as correlated evidence
/// (run id, product id, request item) for the governance policy to check.
///
/// It is not registered in dependency injection in Phase 6.2; wiring it into the request flow is a later phase.
/// </summary>
public sealed class CatalogueProductRelevanceEvaluator : IProductRelevanceEvaluator
{
    /// <summary>The evidence source recorded for this adapter.</summary>
    public const string SourceName = "catalogue+ProductRelevance";

    private readonly ICatalogueQueries _catalogue;
    private readonly IGovernanceClock _clock;

    /// <summary>Creates the adapter.</summary>
    public CatalogueProductRelevanceEvaluator(ICatalogueQueries catalogue, IGovernanceClock clock)
    {
        ArgumentNullException.ThrowIfNull(catalogue);
        ArgumentNullException.ThrowIfNull(clock);
        _catalogue = catalogue;
        _clock = clock;
    }

    /// <inheritdoc />
    public async Task<ProductRelevanceEvidence?> EvaluateAsync(ProductRelevanceQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);

        var product = await _catalogue.GetProductAsync(query.ProductId, cancellationToken).ConfigureAwait(false);
        if (product is null)
        {
            // No authoritative product means no evidence. The policy fails closed on this.
            return null;
        }

        var result = ProductRelevance.Evaluate(query.ItemDescription, product.Name, product.Description, product.Category.Name);

        return new ProductRelevanceEvidence(
            new EvidenceMetadata(SourceName, _clock.UtcNow),
            query.RunId,
            product.Id,
            query.ItemDescription,
            result.IsRelevant,
            result.Message);
    }
}
