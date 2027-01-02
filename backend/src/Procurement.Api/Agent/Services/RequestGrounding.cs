using System.Globalization;
using System.Text.RegularExpressions;

namespace Procurement.Api.Agent;

/// <summary>
/// Backend check that a number the model "extracted" really appears in what the user typed. "Do not guess the quantity or
/// the budget" is only a prompt instruction; this makes it a rule enforced in code. A number the user did not write is
/// dropped (so the agent asks for it) and a note explains why.
/// </summary>
public static partial class RequestGrounding
{
    public static NormalizedRequestDraft Apply(NormalizedRequestDraft draft, string message, out IReadOnlyList<string> notes)
    {
        var found = NumbersIn(message);
        var list = new List<string>();

        var quantity = draft.Quantity;
        if (quantity is { } q && !found.Contains(q))
        {
            quantity = null;
            list.Add("The AI proposed a quantity that is not in your message, so it was ignored.");
        }

        var budget = draft.BudgetAmount;
        if (budget is { } b && !found.Contains(b))
        {
            budget = null;
            list.Add("The AI proposed a budget that is not in your message, so it was ignored.");
        }

        notes = list;
        return new NormalizedRequestDraft
        {
            Intent = draft.Intent,
            ItemDescription = draft.ItemDescription,
            CategoryHint = draft.CategoryHint,
            Quantity = quantity,
            BudgetAmount = budget,
            Currency = draft.Currency,
            DeliveryLocation = draft.DeliveryLocation,
            Deadline = draft.Deadline,
            Specifications = draft.Specifications,
            AdditionalConstraints = draft.AdditionalConstraints,
        };
    }

    [GeneratedRegex(@"(\d+(?:[.,]\d+)*)\s*(k\b)?|([a-z]+)", RegexOptions.IgnoreCase)]
    private static partial Regex Token();

    private static readonly Dictionary<string, int> Units = new(StringComparer.OrdinalIgnoreCase)
    {
        ["zero"] = 0, ["one"] = 1, ["two"] = 2, ["three"] = 3, ["four"] = 4, ["five"] = 5, ["six"] = 6, ["seven"] = 7,
        ["eight"] = 8, ["nine"] = 9, ["ten"] = 10, ["eleven"] = 11, ["twelve"] = 12, ["thirteen"] = 13, ["fourteen"] = 14,
        ["fifteen"] = 15, ["sixteen"] = 16, ["seventeen"] = 17, ["eighteen"] = 18, ["nineteen"] = 19, ["twenty"] = 20,
        ["thirty"] = 30, ["forty"] = 40, ["fifty"] = 50, ["sixty"] = 60, ["seventy"] = 70, ["eighty"] = 80, ["ninety"] = 90,
        ["a"] = 1, ["an"] = 1,
    };

    /// <summary>Every number the user wrote, as digits ("1,000", "2.5k") or words ("twenty five", "two dozen").</summary>
    public static HashSet<decimal> NumbersIn(string message)
    {
        var numbers = new HashSet<decimal>();
        decimal total = 0, current = 0;
        var inWords = false;

        void Flush()
        {
            if (inWords)
            {
                numbers.Add(total + current);
            }

            total = 0;
            current = 0;
            inWords = false;
        }

        foreach (Match m in Token().Matches(message))
        {
            if (m.Groups[3].Success)
            {
                var word = m.Groups[3].Value.ToLowerInvariant();
                if (word is "a" or "an")
                {
                    // "a dozen" counts; a stray "a" does not start a number by itself.
                    if (inWords) { Flush(); }
                    continue;
                }

                if (Units.TryGetValue(word, out var unit))
                {
                    current += unit;
                    inWords = true;
                }
                else if (word == "hundred" && inWords)
                {
                    current = (current == 0 ? 1 : current) * 100;
                }
                else if (word == "thousand" && inWords)
                {
                    total += (current == 0 ? 1 : current) * 1000;
                    current = 0;
                }
                else if (word == "dozen")
                {
                    current = (inWords && current != 0 ? current : 1) * 12;
                    inWords = true;
                }
                else
                {
                    Flush();
                }

                continue;
            }

            Flush();
            var digits = m.Groups[1].Value.Replace(",", string.Empty);
            if (decimal.TryParse(digits, NumberStyles.Number, CultureInfo.InvariantCulture, out var value))
            {
                numbers.Add(m.Groups[2].Success ? value * 1000 : value);
            }
        }

        Flush();
        return numbers;
    }
}
