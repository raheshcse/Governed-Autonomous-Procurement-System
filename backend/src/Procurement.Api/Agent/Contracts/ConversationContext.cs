using Procurement.Api.Presentation;

namespace Procurement.Api.Agent;

// What a follow-up message can be about. The server builds it from the saved conversation of the signed-in requester; nothing in it comes from the browser or from another
// conversation. It is reading matter for the agent: no part of it can be changed through it.

/// <summary>The saved conversation before the current message: the last messages and the last recommendations, oldest first.</summary>
public sealed record ConversationContext(IReadOnlyList<ConversationTurn> Turns, IReadOnlyList<RecommendationFacts> Recommendations)
{
    public static ConversationContext Empty { get; } = new([], []);

    public RecommendationFacts? Latest => Recommendations.Count > 0 ? Recommendations[^1] : null;
}

public sealed record ConversationTurn(string Role, string Text);

/// <summary>
/// One recommendation as it was recorded, in the words that its requester may read. The names, codes and calculations of the internal rules are not in it, so no answer can repeat
/// them. <see cref="Outcome"/> is null once there is an order: from then on the order says how things stand. Money is text with its currency, so that no model has to convert cents.
/// </summary>
public sealed record RecommendationFacts(
    string ProductName,
    string Sku,
    string CategoryName,
    string SupplierName,
    string SupplierStatus,
    int? Quantity,
    string UnitPrice,
    string? Total,
    int? StockOnHand,
    IReadOnlyList<string> OtherOptions,
    IReadOnlyList<string> CatalogueChecks,
    ProcurementOutcome? Outcome,
    IReadOnlyList<BusinessCheck> RequiredChecks,
    IReadOnlyList<string> NotKnown,
    OrderFacts? SubmittedOrder);

public sealed record OrderFacts(string OrderNumber, string Status, string Meaning);
