using Procurement.Api.Catalogue;

namespace Procurement.Api.Agent;

/// <summary>Simple, deterministic word matching used by the catalogue search tool. No model involved.</summary>
public static class ProductSearch
{
    public static IReadOnlyList<string> Tokens(string? query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return Array.Empty<string>();
        }

        return query
            .ToLowerInvariant()
            .Split(new[] { ' ', ',', ';', '.', '-', '/', '(', ')', '"', '\'', '\n', '\t' }, StringSplitOptions.RemoveEmptyEntries)
            .Where(t => t.Length > 1)
            .Select(Singular)
            .Distinct()
            .ToList();
    }

    // "helmets" -> "helmet", "batteries" -> "battery". Good enough for catalogue words; not a language model.
    internal static string Singular(string word)
    {
        if (word.Length > 4 && word.EndsWith("ies", StringComparison.Ordinal))
        {
            return word[..^3] + "y";
        }

        if (word.Length > 3 && word.EndsWith('s') && !word.EndsWith("ss", StringComparison.Ordinal))
        {
            return word[..^1];
        }

        return word;
    }

    /// <summary>True when EVERY word appears somewhere in the product's name, SKU, description, category or supplier.</summary>
    public static bool Matches(ProductDto product, IReadOnlyList<string> tokens)
    {
        if (tokens.Count == 0)
        {
            return true;
        }

        var haystack = $"{product.Name} {product.Sku} {product.Description} {product.Category.Name} {product.Supplier.Name}".ToLowerInvariant();
        return tokens.All(haystack.Contains);
    }

    public static bool MatchesName(string name, IReadOnlyList<string> tokens)
    {
        var lower = name.ToLowerInvariant();
        return tokens.All(lower.Contains);
    }
}
