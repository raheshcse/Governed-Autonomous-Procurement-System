using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace VerbaLedgerCompatibility;

/// <summary>
/// A second, separate check of a ledger file, written from the documented rules (Phase 7.3.3 sections 6.7 and 6.8). It does not call the SDK,
/// so an SDK mistake cannot hide itself. It is harness code, not the Phase 4 verifier.
/// </summary>
internal static class ChainCheck
{
    internal sealed record Result(bool Ok, int Entries, string? Problem);

    public static Result File(string path)
    {
        var bytes = System.IO.File.ReadAllBytes(path);
        if (bytes.Length == 0) return new Result(true, 0, null);
        if (bytes[^1] != (byte)'\n') return new Result(false, 0, "no final newline");
        if (Array.IndexOf(bytes, (byte)'\r') >= 0) return new Result(false, 0, "carriage return in file");
        var lines = Encoding.UTF8.GetString(bytes, 0, bytes.Length - 1).Split('\n');
        var previous = new string('0', 64);
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < lines.Length; i++)
        {
            try
            {
                using var doc = JsonDocument.Parse(lines[i]);
                var root = doc.RootElement;
                if (root.EnumerateObject().Count() != 13) return new Result(false, i, $"line {i + 1}: not exactly 13 fields");
                if (root.GetProperty("sequence").GetInt32() != i) return new Result(false, i, $"line {i + 1}: wrong sequence");
                if (root.GetProperty("prev_hash").GetString() != previous) return new Result(false, i, $"line {i + 1}: broken link");
                if (!ids.Add(root.GetProperty("entry_id").GetString()!)) return new Result(false, i, $"line {i + 1}: entry id repeated");
                var text = new StringBuilder();
                Canonical(text, root, topLevel: true);
                var hash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
                if (hash != root.GetProperty("entry_hash").GetString()) return new Result(false, i, $"line {i + 1}: hash mismatch");
                previous = hash;
            }
            catch (JsonException)
            {
                return new Result(false, i, $"line {i + 1}: not valid JSON");
            }
        }

        return new Result(true, lines.Length, null);
    }

    /// <summary>Numbers are copied from the raw text, because the SDK writes the same number text in the line and in the hashed form.</summary>
    private static void Canonical(StringBuilder sb, JsonElement e, bool topLevel = false)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var first = true;
                foreach (var p in e.EnumerateObject().Where(p => !topLevel || p.Name != "entry_hash").OrderBy(p => p.Name, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    Text(sb, p.Name);
                    sb.Append(':');
                    Canonical(sb, p.Value);
                }

                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append('[').AppendJoin(',', e.EnumerateArray().Select(x => { var b = new StringBuilder(); Canonical(b, x); return b.ToString(); })).Append(']');
                break;
            case JsonValueKind.String: Text(sb, e.GetString()!); break;
            default: sb.Append(e.GetRawText()); break;
        }
    }

    private static void Text(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            sb.Append(c switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t", '\b' => "\\b", '\f' => "\\f",
                < ' ' or > '~' => "\\u" + ((int)c).ToString("x4", CultureInfo.InvariantCulture),
                _ => c.ToString(),
            });
        }

        sb.Append('"');
    }
}
