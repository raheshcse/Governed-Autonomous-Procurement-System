using System.Globalization;
using SuperSemantics.Vsl;

namespace VslGovernanceDemo;

/// <summary>Helpers for reading ledger entries. Gate-decision and action records are both MONITOR entries; the payload tells them apart.</summary>
public static class LedgerEvidence
{
    public static IReadOnlyList<LedgerEntry> ForDecision(VerbaLedger ledger, string decisionId) =>
        ledger.Store.AllEntries().Where(e => e.DecisionId == decisionId).OrderBy(e => e.Sequence).ToList();

    public static bool IsGateDecision(LedgerEntry entry) =>
        entry.Payload.ContainsKey(LedgerWire.PrimitiveNameKey) && entry.Payload.GetValueOrDefault(LedgerWire.GateAllowedKey) is bool;

    public static bool IsAction(LedgerEntry entry) =>
        entry.Payload.GetValueOrDefault(LedgerWire.ActionKey) is IReadOnlyDictionary<string, object?> or IDictionary<string, object?>;

    public static string? GateName(LedgerEntry entry) => Text(entry.Payload.GetValueOrDefault(LedgerWire.PrimitiveNameKey));

    public static bool? GateAllowed(LedgerEntry entry) => entry.Payload.GetValueOrDefault(LedgerWire.GateAllowedKey) as bool?;

    public static string? ActionName(LedgerEntry entry) => entry.Payload.GetValueOrDefault(LedgerWire.ActionKey) switch
    {
        IReadOnlyDictionary<string, object?> r when r.TryGetValue("name", out var n) => Text(n),
        IDictionary<string, object?> d when d.TryGetValue("name", out var n) => Text(n),
        _ => null,
    };

    public static double? Number(LedgerEntry entry, string key) =>
        entry.Payload.GetValueOrDefault(key) is { } v && v is not string && v is not bool ? Convert.ToDouble(v, CultureInfo.InvariantCulture) : null;

    private static string? Text(object? value) => value is null ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
}
