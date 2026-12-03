using System.Text;

namespace Procurement.Api.Agent;

/// <summary>Cleans text that came from the user or the model before it is stored or shown.</summary>
public static class TextSanitizer
{
    public static string? Clean(string? text, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return null;
        }

        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            builder.Append(char.IsControl(ch) && ch != '\n' ? ' ' : ch);
        }

        var cleaned = builder.ToString().Trim();
        if (cleaned.Length == 0)
        {
            return null;
        }

        return cleaned.Length <= maxLength ? cleaned : cleaned[..maxLength].TrimEnd();
    }

    public static IReadOnlyList<string> CleanList(IEnumerable<string?>? items, int maxItems, int maxLength) =>
        (items ?? Array.Empty<string?>())
            .Select(i => Clean(i, maxLength))
            .Where(i => i is not null)
            .Select(i => i!)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(maxItems)
            .ToList();
}
