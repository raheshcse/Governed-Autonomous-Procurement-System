using System.Numerics;
using System.Text;
using AuditLedger.Format;
using Procurement.Api.GovernanceAudit;
using SuperSemantics.Vsl;

namespace Procurement.AuditTrail.Tests;

/// <summary>Phase 3, step 3.2: the strict format core. It is written independently of the VSL SDK, so the SDK is used here as the other opinion.</summary>
public class LedgerFormatTests
{
    [Fact]
    public void Every_double_is_written_exactly_as_the_SDK_writes_it()
    {
        var random = new Random(20261224);
        var values = new List<double> { 0.0, -0.0, 1, -1, 2.0, 0.1, 1e-4, 1e-5, 9.999e-5, 123456789012345680, 1e15, 1e16, 1e17, 9999999999999998, 99999999999999990, 5e-324, double.MaxValue, double.MinValue, 1.7976931348623157e308, 1.0000000000000002, 1766534400.123456, 9.999999999999999e22, 1e22, 1e23 };
        for (var i = 0; i < 100_000; i++)
        {
            var d = BitConverter.Int64BitsToDouble(random.NextInt64(long.MinValue, long.MaxValue));
            if (double.IsFinite(d))
            {
                values.Add(d);
            }

            values.Add(Math.Round(random.NextDouble() * Math.Pow(10, random.Next(-8, 20)), random.Next(0, 6)));
        }

        Assert.All(values, v => Assert.Equal(PythonJson.FormatFloat(v), CanonicalJson.Double(v)));
    }

    [Fact]
    public void Strings_keys_and_nested_values_hash_exactly_as_the_SDK_hashes_them()
    {
        var payload = new Dictionary<string, object?>
        {
            ["b"] = "caf\u00e9 \ud83d\ude80 \"q\" \\ / \t\n\r\b\f \u0001 \u007f \u2028", ["a"] = null, ["Z"] = true, ["\ue000"] = 1L, ["\ud83d\ude00"] = 2L, ["\u00e9"] = -5L, ["n"] = new Dictionary<string, object?> { ["y"] = 1.0, ["x"] = 1L },
            ["l"] = new List<object?> { 1L, 2.0, "s", null, false }, ["big"] = BigInteger.Parse("123456789012345678901234567890"),
        };
        Assert.Equal(PythonJson.SerializeCompact(payload), CanonicalJson.Text(payload));
    }

    [Fact]
    public void A_ledger_written_by_the_SDK_reads_clean_and_every_hash_is_the_same()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var ledger = new VerbaLedger(new JsonlLedgerStore(path));
            foreach (var type in Enum.GetValues<LedgerEntryType>())
            {
                ledger.Write(type, "id", "cluster", "instance", "decision", null, new Dictionary<string, object?> { ["d"] = 2.0, ["i"] = 2, ["t"] = "\u00fc\ud83d\ude80", ["o"] = new Dictionary<string, object?> { ["k"] = 1e-7 } });
            }

            var scan = LedgerScan.Read(File.ReadAllBytes(path));

            Assert.True(scan.IsClean, scan.FirstError?.Code);
            Assert.Equal(ledger.Store.AllEntries().Select(e => e.EntryHash), scan.Records.Select(r => r.ComputedHash));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A_ledger_written_by_the_Python_package_reads_clean()
    {
        // Written once by vsl-core 0.4.0 (Python): 40 entries, all seven entry types, random floats, big integers, nested values and non-ASCII text.
        var bytes = Convert.FromBase64String(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "fixtures", "python-vsl-core-0.4.0.b64")));

        var scan = LedgerScan.Read(bytes);

        Assert.True(scan.IsClean, scan.FirstError?.Code);
        Assert.Equal(40, scan.Records.Count);
        Assert.Empty(scan.Findings);
    }

    private static byte[] ThreeEntries()
    {
        var path = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".jsonl");
        try
        {
            var ledger = new VerbaLedger(new JsonlLedgerStore(path));
            for (var i = 0; i < 3; i++)
            {
                ledger.Write(LedgerEntryType.Monitor, "id", decisionId: "d" + i, payload: new Dictionary<string, object?> { ["n"] = i });
            }

            return File.ReadAllBytes(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static string[] Split(byte[] b) => Encoding.UTF8.GetString(b).TrimEnd('\n').Split('\n');

    private static byte[] Join(params string[] lines) => Encoding.UTF8.GetBytes(string.Concat(lines.Select(l => l + "\n")));

    public static TheoryData<string, string> Damage() => new()
    {
        { "payload changed", Codes.HashMismatch }, { "middle line removed", Codes.SequenceGap }, { "first line removed", Codes.GenesisInvalid }, { "lines swapped", Codes.SequenceGap }, { "line repeated", Codes.SequenceDuplicate },
        { "final newline missing", Codes.FinalNewlineMissing }, { "last line cut", Codes.LineTruncated }, { "blank line", Codes.BlankLine }, { "carriage returns", Codes.CrPresent }, { "byte order mark", Codes.BomPresent },
        { "not UTF-8", Codes.EncodingInvalid }, { "array line", Codes.LineNotObject }, { "key twice", Codes.KeyDuplicate }, { "extra field", Codes.FieldUnknown }, { "missing field", Codes.FieldMissing },
        { "sequence as text", Codes.TypeInvalid }, { "sequence as 1.0", Codes.TypeInvalid }, { "NaN", Codes.JsonMalformed }, { "infinite number", Codes.NumberInvalid }, { "lone surrogate", Codes.UnicodeInvalid },
        { "unknown entry type", Codes.EntryTypeUnknown }, { "other schema", Codes.SchemaUnsupported }, { "line too long", Codes.LineTooLong }, { "integer became float", Codes.HashMismatch }, { "two objects on a line", Codes.JsonMalformed },
        { "upper-case hash", Codes.TypeInvalid }, { "comment", Codes.JsonMalformed },
    };

    [Theory]
    [MemberData(nameof(Damage))]
    public void Every_kind_of_damage_is_found_and_named(string kind, string expected)
    {
        var good = ThreeEntries();
        var l = Split(good);
        byte[] bad = kind switch
        {
            "payload changed" => Join(l[0], l[1].Replace("\"n\": 1", "\"n\": 9"), l[2]),
            "middle line removed" => Join(l[0], l[2]),
            "first line removed" => Join(l[1], l[2]),
            "lines swapped" => Join(l[0], l[2], l[1]),
            "line repeated" => Join(l[0], l[1], l[1], l[2]),
            "final newline missing" => good[..^1],
            "last line cut" => good[..^40],
            "blank line" => Join(l[0], "", l[1], l[2]),
            "carriage returns" => Encoding.UTF8.GetBytes(string.Concat(l.Select(x => x + "\r\n"))),
            "byte order mark" => [0xEF, 0xBB, 0xBF, .. good],
            "not UTF-8" => [.. good, 0xFF, 0xFE, (byte)'\n'],
            "array line" => Join(l[0], "[1]", l[2]),
            "key twice" => Join(l[0], l[1].Replace("{\"caused_by\"", "{\"identity_key\": \"x\", \"caused_by\""), l[2]),
            "extra field" => Join(l[0], l[1].Replace("{\"caused_by\"", "{\"aaa\": 1, \"caused_by\""), l[2]),
            "missing field" => Join(l[0], l[1].Replace("\"cluster_key\": null, ", ""), l[2]),
            "sequence as text" => Join(l[0], l[1].Replace("\"sequence\": 1", "\"sequence\": \"1\""), l[2]),
            "sequence as 1.0" => Join(l[0], l[1].Replace("\"sequence\": 1", "\"sequence\": 1.0"), l[2]),
            "NaN" => Join(l[0], l[1].Replace("\"n\": 1", "\"n\": NaN"), l[2]),
            "infinite number" => Join(l[0], l[1].Replace("\"n\": 1", "\"n\": 1e999"), l[2]),
            "lone surrogate" => Join(l[0], l[1].Replace("\"n\": 1", "\"n\": \"\\ud800\""), l[2]),
            "unknown entry type" => Join(l[0], l[1].Replace("MONITOR", "OTHER"), l[2]),
            "other schema" => Join(l[0], l[1].Replace("\"schema_version\": \"1.0\"", "\"schema_version\": \"9\""), l[2]),
            "line too long" => Join(l[0], l[1].Replace("\"n\": 1", "\"n\": \"" + new string('x', 70_000) + "\""), l[2]),
            "integer became float" => Join(l[0], l[1].Replace("\"n\": 1", "\"n\": 1.0"), l[2]),
            "two objects on a line" => Join(l[0], l[1] + l[1], l[2]),
            "upper-case hash" => Join(l[0], l[1].Replace(HashOf(l[1]), HashOf(l[1]).ToUpperInvariant()), l[2]),
            "comment" => Join(l[0], "/* c */" + l[1], l[2]),
            _ => throw new ArgumentOutOfRangeException(kind),
        };
        Assert.NotEqual(good, bad);

        var scan = LedgerScan.Read(bad);

        Assert.False(scan.IsClean);
        Assert.Contains(scan.Findings, f => f.Code == expected && f.Severity == FindingSeverity.Error);
        Assert.NotEqual(VerificationStatus.Valid, Codes.Overall(scan.Findings));
    }

    private static string HashOf(string line) => (string)StrictJson.ParseObject(Encoding.UTF8.GetBytes(line))["entry_hash"]!;

    [Fact]
    public void Every_single_byte_change_in_a_ledger_is_noticed()
    {
        var good = ThreeEntries();
        for (var i = 0; i < good.Length; i++)
        {
            var bad = (byte[])good.Clone();
            bad[i] ^= 0x01;
            var scan = LedgerScan.Read(bad);
            // A change in the last digit of a float can leave its VALUE the same, so the entry hash still fits. That is reported as a note about the stored text, not as damage.
            Assert.True(!scan.IsClean || scan.Findings.Any(f => f.Code == Codes.NonCanonicalLine), $"Byte {i} was changed without being noticed.");
        }
    }

    [Fact]
    public void Records_after_the_first_failure_are_marked_conditional()
    {
        var l = Split(ThreeEntries());
        var scan = LedgerScan.Read(Join(l[0].Replace("\"n\": 0", "\"n\": 5"), l[1].Replace("\"n\": 1", "\"n\": 5"), l[2]));

        Assert.False(scan.FirstError!.Conditional);
        Assert.Contains(scan.Findings, f => f.Line == 2 && f.Conditional);
    }

    [Fact]
    public void The_format_contract_and_the_record_builder_know_exactly_the_same_template_keys()
    {
        Assert.Equal(AuditRecordBuilder.AllowedKeys.Order(StringComparer.Ordinal), AuditContract.TemplateKeys.Order(StringComparer.Ordinal));
        Assert.Equal(AuditRecordBuilder.ConditionOrder, AuditContract.Conditions);
        Assert.Empty(AuditContract.TemplateKeys.Intersect(AuditContract.WriteTimeKeys));
    }

    [Theory]
    [InlineData("a b\n")]
    [InlineData("")]
    [InlineData("Allowed")]
    [InlineData("summary")]
    [InlineData("INV-01")]
    [InlineData("MFG-001")]
    [InlineData("2026-12-24T01:02:03Z")]
    [InlineData("x; DROP TABLE")]
    [InlineData("0000000000000000000000000000000000000000000000000000000000000000")]
    public void The_format_contract_and_the_record_builder_judge_text_values_the_same_way(string text)
    {
        foreach (var key in AuditContract.TemplateKeys)
        {
            var builder = AuditRecordBuilder.CheckValue(key, text) is null;
            var contract = AuditContract.FirstViolation(new Dictionary<string, object?> { [key] = text }) != key;
            Assert.True(builder == contract, $"They disagree about '{key}'.");
        }
    }
}
