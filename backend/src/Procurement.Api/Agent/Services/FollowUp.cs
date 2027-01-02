using System.Text.RegularExpressions;
using Procurement.Api.Presentation;

namespace Procurement.Api.Agent;

/// <summary>What a message asks of the assistant.</summary>
public enum MessageIntent
{
    /// <summary>Find something to buy, change such a request, or answer a question about it.</summary>
    Procurement,

    /// <summary>Anything else: a question about what was recommended, governance or an order, or ordinary conversation. It is answered; no purchase is started.</summary>
    FollowUp,
}

/// <summary>
/// Decides whether a message starts (or continues) a purchase or is answered from the conversation. The model says what it thinks; these rules check it against what it extracted and
/// against the message, because a model that extracts nothing must not send a question back to "What would you like to buy?". The decision cannot approve or order anything.
/// </summary>
public static partial class MessageIntents
{
    public static MessageIntent Decide(NormalizedRequestDraft grounded, string message, ConversationContext context, NormalizedRequest? openRequest)
    {
        var hasItem = !string.IsNullOrWhiteSpace(grounded.ItemDescription);
        var hasAnything = hasItem || grounded.Quantity is not null || grounded.BudgetAmount is not null || !string.IsNullOrWhiteSpace(grounded.DeliveryLocation)
            || !string.IsNullOrWhiteSpace(grounded.Deadline) || !string.IsNullOrWhiteSpace(grounded.Currency) || grounded.Specifications.Count > 0 || grounded.AdditionalConstraints.Count > 0;

        switch (grounded.Intent?.Trim().ToLowerInvariant())
        {
            case "question" or "conversation":
                // A complete request in a conversation that has nothing to ask about yet is a request, whatever it was called.
                return hasItem && grounded.Quantity is not null && context.Recommendations.Count == 0 && !IsQuestion(message) ? MessageIntent.Procurement : MessageIntent.FollowUp;
            default:
                if (hasAnything)
                {
                    return MessageIntent.Procurement;
                }

                // Nothing to buy was found. A question is answered. Other words are an answer to an open question, or the start of a request that needs one.
                return IsQuestion(message) || (openRequest is null && context.Recommendations.Count > 0 && grounded.Intent is null) ? MessageIntent.FollowUp : MessageIntent.Procurement;
        }
    }

    [GeneratedRegex(@"\?\s*$|^\s*(why|how|what|which|when|where|who|explain|describe|clarify|summari[sz]e|tell\s+me)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Question();

    internal static bool IsQuestion(string message) => Question().IsMatch(message);
}

/// <summary>
/// Reads "recommend 2 wireless keyboards for my office" without a model. Used only when the model returned nothing at all for a message that plainly asks for something, so that a
/// person is not asked again for what they already wrote. It takes only the person's own words, and only when exactly one number is in the message: with a second number (a budget,
/// a size) it could lose a condition, so then the assistant asks.
/// </summary>
public static partial class PlainRequest
{
    [GeneratedRegex(@"\b(recommend|buy|purchase|order|procure|source|need|want|find|get|require|looking\s+for)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Asks();

    [GeneratedRegex(@"^\s*(why|how|what|which|when|where|who|explain|describe|clarify|summari[sz]e|tell\s+me)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AsksWhy();

    [GeneratedRegex(@"(?<![\w$€£.,-])(\d{1,3}(?:,\d{3})+|\d{1,7}|one|two|three|four|five|six|seven|eight|nine|ten|eleven|twelve|fifteen|twenty|dozen)\s+(?:(?:units?|pieces?|pcs|box(?:es)?|packs?|cartons?|pairs?|bottles?|rolls?|sets?)\s+of\s+)?(?<item>[a-z][\w'/-]*(?:[ ]+[\w'/-]+){0,7})", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex NumberThenWords();

    [GeneratedRegex(@"\s+(for|with|from|under|below|that|which|in|by|to|at|on|and|please|asap)\b.*$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Rest();

    /// <summary>"2 more of these" points at something said before. That is not a name of a product.</summary>
    [GeneratedRegex(@"^(more|others?|another|of|them|these|those|this|that|such|same|the\s+same|extra|additional|times?|days?|weeks?|months?|options?|alternatives?)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Pointing();

    public static (string Item, int Quantity)? Read(string message)
    {
        if (!Asks().IsMatch(message) || AsksWhy().IsMatch(message) || RequestGrounding.NumbersIn(message) is not { Count: 1 } numbers
            || numbers.Single() is not (>= 1 and <= RequestNormalizer.MaxQuantity) or { Scale: > 0 })
        {
            return null;
        }

        var quantity = (int)numbers.Single();
        foreach (Match match in NumberThenWords().Matches(message))
        {
            if (!RequestGrounding.NumbersIn(match.Groups[1].Value).Contains(quantity))
            {
                continue;
            }

            var item = Rest().Replace(match.Groups["item"].Value, string.Empty).Trim();
            return item.Length > 1 && !Pointing().IsMatch(item) ? (item, quantity) : null;
        }

        return null;
    }
}

/// <summary>The plain answer from the recorded facts, for when the model gives none that can be read. It says less, but nothing that was not recorded.</summary>
public static class RecordedAnswer
{
    public static string From(ConversationContext context)
    {
        if (context.Latest is not { } r)
        {
            return "I can recommend products from this catalogue. Tell me what you need and how many units.";
        }

        var text = $"The last recommendation was {(r.Quantity is { } q ? q + " × " : string.Empty)}{r.ProductName} from {r.SupplierName}{(r.Total is null ? string.Empty : ", " + r.Total)}. ";
        text += r.Outcome is { State: OutcomeStates.Ready } ? "It passed every required check. That is not an approval. "
            : r.Outcome is { } why ? string.Concat(new[] { why.Title, why.Message }.Concat(why.Reasons.Select(x => $"{x.Title} {x.Message}".Trim())).Concat(why.NextSteps).Select(s => s + " "))
            : string.Empty;
        return text + (r.SubmittedOrder is { } o ? $"It was submitted as {o.OrderNumber}: {o.Meaning}" : "It has not been submitted as an order.");
    }
}
