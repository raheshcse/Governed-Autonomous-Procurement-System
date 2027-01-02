namespace Procurement.Api.Agent;

/// <summary>Turns the model's draft into a clean <see cref="NormalizedRequest"/>. Pure code: it only validates and converts, never invents.</summary>
public static class RequestNormalizer
{
    public const int MaxQuantity = 1_000_000;
    public const decimal MaxBudget = 100_000_000m;

    public static NormalizedRequest FromDraft(NormalizedRequestDraft draft, NormalizedRequest? previous = null)
    {
        var p = previous ?? NormalizedRequest.Empty;

        var quantity = draft.Quantity is >= 1 and <= MaxQuantity ? draft.Quantity : p.Quantity;

        long? budgetCents = p.BudgetCents;
        if (draft.BudgetAmount is > 0 and <= MaxBudget)
        {
            budgetCents = (long)Math.Round(draft.BudgetAmount.Value * 100m, MidpointRounding.AwayFromZero);
        }

        var currency = CleanCurrency(draft.Currency) ?? p.Currency;

        return new NormalizedRequest(
            TextSanitizer.Clean(draft.ItemDescription, 200) ?? p.ItemDescription,
            TextSanitizer.Clean(draft.CategoryHint, 100) ?? p.CategoryHint,
            quantity,
            budgetCents,
            currency,
            TextSanitizer.Clean(draft.DeliveryLocation, 200) ?? p.DeliveryLocation,
            TextSanitizer.Clean(draft.Deadline, 100) ?? p.Deadline,
            Merge(p.Specifications, TextSanitizer.CleanList(draft.Specifications, 10, 150)),
            Merge(p.AdditionalConstraints, TextSanitizer.CleanList(draft.AdditionalConstraints, 10, 150)));
    }

    private static string? CleanCurrency(string? value)
    {
        var v = value?.Trim().ToUpperInvariant();
        return v is { Length: 3 } && v.All(char.IsAsciiLetter) ? v : null;
    }

    private static IReadOnlyList<string> Merge(IReadOnlyList<string> old, IReadOnlyList<string> added) =>
        old.Concat(added).Distinct(StringComparer.OrdinalIgnoreCase).Take(10).ToList();
}

/// <summary>Decides what the user must still tell us. Item and quantity are required; a budget needs its currency.</summary>
public static class MissingInformationDetector
{
    public static IReadOnlyList<MissingInformation> Detect(NormalizedRequest request)
    {
        var missing = new List<MissingInformation>();

        if (string.IsNullOrWhiteSpace(request.ItemDescription))
        {
            missing.Add(new MissingInformation("item", "What would you like to buy?"));
        }

        if (request.Quantity is null)
        {
            missing.Add(new MissingInformation("quantity", "How many units do you need?"));
        }

        if (request.BudgetCents is not null && string.IsNullOrWhiteSpace(request.Currency))
        {
            missing.Add(new MissingInformation("budget_currency", "Which currency is your budget in (for example NZD)?"));
        }

        return missing;
    }

    /// <summary>Things that do not block a search but are worth telling the user are unknown.</summary>
    public static IReadOnlyList<string> OptionalGaps(NormalizedRequest request)
    {
        var gaps = new List<string>();
        // A missing spending limit is not reported here: it would read as if no budget were checked. The cost centre's budget is checked in every case (OrganisationalBudgetCheck).
        if (string.IsNullOrWhiteSpace(request.DeliveryLocation))
        {
            gaps.Add("No delivery location was given.");
        }

        return gaps;
    }
}
