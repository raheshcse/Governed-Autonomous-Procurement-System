namespace Procurement.Api.Agent;

public sealed record RelevanceResult(bool IsRelevant, string Message);

/// <summary>
/// Deterministic "is this product the thing the user asked for?" check. No model and no per-product rules.
///
/// Why it exists: the catalogue search is intentionally lenient (it also matches supplier names and can list a whole
/// category), so the products the agent has SEEN are not the products that MATCH. Before this check, every seen product
/// went straight to price, supplier and stock validation, and the cheapest one won. A stapler could therefore be
/// recommended for "office chairs". Now relevance is a validation check like budget: an irrelevant product fails it and
/// can never be selected, ranked, or used as the cheapest fallback.
///
/// The rule works for any industry because it only compares words from the request with words from the catalogue:
///  1. The request's HEAD NOUN (the main thing wanted, e.g. "chair" in "ergonomic office chairs") must be the head noun of
///     the product's NAME ("Laptop Bag" is a bag, not a laptop). Colour, size and model words at the end of a name are skipped.
///  2. At least half of the request's words must appear in the product's name, description or category
///     (supplier names and SKUs are NOT used, so "Pacific Office Supplies" cannot make a stapler an "office" chair).
/// Missing is never guessed: if nothing matches, the answer is "no suitable match".
/// </summary>
public static class ProductRelevance
{
    // Words that carry no product meaning in a request.
    private static readonly HashSet<string> Filler = new(StringComparer.Ordinal)
    {
        "a", "an", "the", "of", "and", "or", "to", "in", "on", "at", "by", "some", "any", "new", "good", "best", "cheap",
        "cheapest", "quality", "high", "need", "needs", "want", "please", "recommend", "buy", "order", "item", "items", "unit", "units",
    };

    // Words that split a noun phrase from its qualifiers: "chairs for office use" -> "chairs".
    private static readonly string[] PhraseBreaks = { " for ", " with ", " from ", " under ", " that ", " which ", " in ", " - ", ",", "(" };

    // Trailing words in a product NAME that describe it but do not say what it is (colour, size, grade, model line).
    private static readonly HashSet<string> NameQualifiers = new(StringComparer.Ordinal)
    {
        "yellow", "white", "black", "red", "blue", "green", "grey", "gray", "orange", "silver", "brown", "pink", "purple",
        "small", "medium", "large", "xl", "xxl", "mini", "max", "pro", "plus", "lite", "standard", "premium", "basic", "deluxe",
        "pack", "set", "box", "bulk", "each", "inch", "cm", "mm", "gb", "tb", "kg", "ml", "litre", "liter", "series", "edition", "model", "gen",
    };

    public static RelevanceResult Evaluate(string? itemDescription, string productName, string? productDescription, string categoryName)
    {
        var wanted = ContentWords(itemDescription);
        if (wanted.Count == 0)
        {
            return new RelevanceResult(false, "The request does not say what product is wanted, so this product cannot be matched to it.");
        }

        var requestHead = HeadOfPhrase(itemDescription!);
        var productHead = NameHead(productName);

        if (requestHead is null || productHead is null || !string.Equals(requestHead, productHead, StringComparison.Ordinal))
        {
            return new RelevanceResult(false,
                $"This is not what was asked for: the request is for \"{itemDescription!.Trim()}\" but this product is \"{productName}\".");
        }

        var haystack = ProductSearch.Tokens($"{productName} {productDescription} {categoryName}").ToHashSet();
        var matched = wanted.Count(w => haystack.Contains(w) || haystack.Any(h => h.Contains(w, StringComparison.Ordinal)));
        if (matched * 2 < wanted.Count)
        {
            return new RelevanceResult(false,
                $"Too few of the requested words (\"{itemDescription!.Trim()}\") match this product's name, description or category.");
        }

        return new RelevanceResult(true, $"\"{productName}\" matches the requested item.");
    }

    private static List<string> ContentWords(string? text) =>
        ProductSearch.Tokens(text)
            .Where(t => !Filler.Contains(t) && t.Any(char.IsLetter))
            .ToList();

    /// <summary>The main noun of what the user asked for: the last content word before any "for/with/under..." qualifier.</summary>
    private static string? HeadOfPhrase(string text)
    {
        var lower = text.ToLowerInvariant();
        var cut = lower.Length;
        foreach (var b in PhraseBreaks)
        {
            var i = lower.IndexOf(b, StringComparison.Ordinal);
            if (i > 0 && i < cut)
            {
                cut = i;
            }
        }

        return ContentWords(lower[..cut]).LastOrDefault();
    }

    /// <summary>What a product IS, from its name: the last word that is not a colour, size, grade or number.</summary>
    private static string? NameHead(string name)
    {
        var lower = name.ToLowerInvariant();
        var cut = lower.Length;
        foreach (var b in PhraseBreaks)
        {
            var i = lower.IndexOf(b, StringComparison.Ordinal);
            if (i > 0 && i < cut)
            {
                cut = i;
            }
        }

        return ProductSearch.Tokens(lower[..cut])
            .Where(t => t.Any(char.IsLetter) && !t.Any(char.IsDigit) && !Filler.Contains(t) && !NameQualifiers.Contains(t))
            .LastOrDefault();
    }
}
