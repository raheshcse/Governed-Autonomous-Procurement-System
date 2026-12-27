using System.Globalization;
using System.Numerics;
using System.Text;
using System.Text.Json;

namespace AuditLedger.Format;

/// <summary>A value that could not be read strictly. <see cref="Code"/> is a finding code, never content from the file.</summary>
public sealed class StrictFormatException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>
/// Reads one JSON value strictly (Phase 7.3.3 section 6). Integers and doubles stay different (1 and 1.0 hash differently), a repeated key is refused instead of silently
/// dropped, and a broken Unicode escape is refused. Values: null, bool, string, BigInteger, double, List, Dictionary.
/// </summary>
public static class StrictJson
{
    private const int MaxDepth = 32;

    public static object? Parse(ReadOnlySpan<byte> utf8)
    {
        var reader = new Utf8JsonReader(utf8, new JsonReaderOptions { MaxDepth = MaxDepth, CommentHandling = JsonCommentHandling.Disallow, AllowTrailingCommas = false });
        try
        {
            if (!reader.Read())
            {
                throw new StrictFormatException(Codes.JsonMalformed);
            }

            var value = ReadValue(ref reader);
            if (reader.Read())
            {
                throw new StrictFormatException(Codes.JsonMalformed);
            }

            return value;
        }
        catch (JsonException)
        {
            throw new StrictFormatException(Codes.JsonMalformed);
        }
    }

    public static Dictionary<string, object?> ParseObject(ReadOnlySpan<byte> utf8) =>
        Parse(utf8) as Dictionary<string, object?> ?? throw new StrictFormatException(Codes.LineNotObject);

    private static object? ReadValue(ref Utf8JsonReader reader)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null: return null;
            case JsonTokenType.True: return true;
            case JsonTokenType.False: return false;
            case JsonTokenType.String: return ReadString(ref reader);
            case JsonTokenType.Number: return ReadNumber(ref reader);
            case JsonTokenType.StartArray:
                var list = new List<object?>();
                while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
                {
                    list.Add(ReadValue(ref reader));
                }

                return list;
            case JsonTokenType.StartObject:
                var map = new Dictionary<string, object?>(StringComparer.Ordinal);
                while (reader.Read() && reader.TokenType != JsonTokenType.EndObject)
                {
                    var key = ReadString(ref reader);
                    if (map.ContainsKey(key))
                    {
                        throw new StrictFormatException(Codes.KeyDuplicate);
                    }

                    reader.Read();
                    map[key] = ReadValue(ref reader);
                }

                return map;
            default:
                throw new StrictFormatException(Codes.JsonMalformed);
        }
    }

    private static string ReadString(ref Utf8JsonReader reader)
    {
        try
        {
            return reader.GetString()!;
        }
        catch (InvalidOperationException)
        {
            throw new StrictFormatException(Codes.UnicodeInvalid); // a lone surrogate escape
        }
    }

    private static object ReadNumber(ref Utf8JsonReader reader)
    {
        var raw = Encoding.ASCII.GetString(reader.ValueSpan);
        if (raw.AsSpan().IndexOfAny('.', 'e', 'E') < 0)
        {
            return raw.Length <= 40 ? BigInteger.Parse(raw, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture) : throw new StrictFormatException(Codes.NumberOutOfRange);
        }

        var value = double.Parse(raw, NumberStyles.Float, CultureInfo.InvariantCulture);
        return double.IsFinite(value) ? value : throw new StrictFormatException(Codes.NumberInvalid);
    }
}

/// <summary>
/// The compact canonical JSON whose SHA-256 is an entry hash: keys sorted by code point, ',' and ':' separators, every character outside printable ASCII as \uXXXX, and
/// doubles laid out as Python's repr does. Written here independently of the VSL SDK and checked against it in the tests.
/// </summary>
public static class CanonicalJson
{
    public static byte[] Bytes(object? value) => Encoding.ASCII.GetBytes(Text(value));

    public static string Hash(object? value) => Hashing.Sha256Hex(Bytes(value));

    public static string Text(object? value)
    {
        var sb = new StringBuilder();
        Write(sb, value, string.Empty);
        return sb.ToString();
    }

    /// <summary>The layout of a ledger line on disk: the same values with a space after each ',' and ':'.</summary>
    public static byte[] StoredForm(object? value)
    {
        var sb = new StringBuilder();
        Write(sb, value, " ");
        return Encoding.ASCII.GetBytes(sb.ToString());
    }

    private static void Write(StringBuilder sb, object? value, string space)
    {
        switch (value)
        {
            case null: sb.Append("null"); break;
            case bool b: sb.Append(b ? "true" : "false"); break;
            case string s: WriteString(sb, s); break;
            case int or long or BigInteger: sb.Append(Convert.ToString(value, CultureInfo.InvariantCulture)); break;
            case double d: sb.Append(Double(d)); break;
            case IReadOnlyDictionary<string, object?> map:
                sb.Append('{');
                var first = true;
                foreach (var key in map.Keys.OrderBy(k => k, CodePointOrder.Instance))
                {
                    if (!first)
                    {
                        sb.Append(',').Append(space);
                    }

                    first = false;
                    WriteString(sb, key);
                    sb.Append(':').Append(space);
                    Write(sb, map[key], space);
                }

                sb.Append('}');
                break;
            case IReadOnlyList<object?> list:
                sb.Append('[');
                for (var i = 0; i < list.Count; i++)
                {
                    if (i > 0)
                    {
                        sb.Append(',').Append(space);
                    }

                    Write(sb, list[i], space);
                }

                sb.Append(']');
                break;
            default:
                throw new StrictFormatException(Codes.TypeInvalid);
        }
    }

    private static void WriteString(StringBuilder sb, string s)
    {
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case >= ' ' and <= '~': sb.Append(c); break;
                default: sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture)); break;
            }
        }

        sb.Append('"');
    }

    /// <summary>Python repr of a finite double: plain digits for exponents from -4 to 15, otherwise d.ddde+XX.</summary>
    public static string Double(double value)
    {
        if (!double.IsFinite(value))
        {
            throw new StrictFormatException(Codes.NumberInvalid);
        }

        if (value == 0)
        {
            return double.IsNegative(value) ? "-0.0" : "0.0";
        }

        // "E16" style output is not shortest; "R" gives the shortest digits that read back to the same value. Only the layout is ours.
        var r = Math.Abs(value).ToString("E16", CultureInfo.InvariantCulture);
        var shortest = Math.Abs(value).ToString("R", CultureInfo.InvariantCulture);
        var digits = new string(shortest.TakeWhile(c => c != 'E').Where(char.IsAsciiDigit).ToArray()).TrimStart('0').TrimEnd('0');
        var exponent = int.Parse(r.AsSpan(r.IndexOf('E') + 1), NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture);
        if (double.Parse(Layout(digits, exponent), NumberStyles.Float, CultureInfo.InvariantCulture) != Math.Abs(value))
        {
            exponent++; // E16 rounded up to the next power of ten (for example 9.999...e22)
        }

        return (value < 0 ? "-" : string.Empty) + Layout(digits, exponent);
    }

    private static string Layout(string digits, int exponent)
    {
        if (exponent is < -4 or >= 16)
        {
            var sign = exponent < 0 ? '-' : '+';
            var mantissa = digits.Length > 1 ? digits[0] + "." + digits[1..] : digits;
            return $"{mantissa}e{sign}{Math.Abs(exponent).ToString("00", CultureInfo.InvariantCulture)}";
        }

        if (exponent < 0)
        {
            return "0." + new string('0', -exponent - 1) + digits;
        }

        return digits.Length <= exponent + 1
            ? digits.PadRight(exponent + 1, '0') + ".0"
            : digits[..(exponent + 1)] + "." + digits[(exponent + 1)..];
    }

    private sealed class CodePointOrder : IComparer<string>
    {
        public static readonly CodePointOrder Instance = new();

        public int Compare(string? x, string? y)
        {
            var a = x!.EnumerateRunes().GetEnumerator();
            var b = y!.EnumerateRunes().GetEnumerator();
            while (true)
            {
                var (hasA, hasB) = (a.MoveNext(), b.MoveNext());
                if (!hasA || !hasB)
                {
                    return hasA.CompareTo(hasB);
                }

                var c = a.Current.Value.CompareTo(b.Current.Value);
                if (c != 0)
                {
                    return c;
                }
            }
        }
    }
}

public static class Hashing
{
    public const string Genesis = "0000000000000000000000000000000000000000000000000000000000000000";

    public static string Sha256Hex(ReadOnlySpan<byte> bytes) => Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));

    public static bool IsHash(string? s) => s is { Length: 64 } && s.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));
}
