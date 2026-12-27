using Procurement.Governance.Models;

namespace Procurement.Governance.Providers;

/// <summary>
/// Answers "is this product what the original request asked for?" for INV-02. Governance does not contain relevance rules:
/// the existing deterministic Phase 5 rules are reused by an adapter that lives in the API project (which owns them) and
/// reads the authoritative product facts itself, so the product name and description never come from the AI model.
/// </summary>
public interface IProductRelevanceEvaluator
{
    /// <summary>Evaluates relevance. Returns null when the product cannot be found or the evaluation cannot be made.</summary>
    Task<ProductRelevanceEvidence?> EvaluateAsync(ProductRelevanceQuery query, CancellationToken cancellationToken);
}
