using System.Globalization;
using Procurement.Governance.Models;

namespace Procurement.Governance.Policies;

/// <summary>Small helpers shared by the policies: invariant-culture formatting and finding/evidence construction.</summary>
internal static class PolicySupport
{
    public static string D(double value) => value.ToString("R", CultureInfo.InvariantCulture);

    public static string L(long value) => value.ToString(CultureInfo.InvariantCulture);

    public static string Text(string? value) => value is null ? "(missing)" : value;

    public static PolicyFinding F(string code, string message) => new PolicyFinding(code, message);

    public static IReadOnlyDictionary<string, string> Map(params (string Key, string Value)[] items)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (key, value) in items)
        {
            map[key] = value;
        }

        return map;
    }
}
