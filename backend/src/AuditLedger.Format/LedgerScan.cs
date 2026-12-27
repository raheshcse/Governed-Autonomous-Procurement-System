using System.Numerics;
using System.Text;

namespace AuditLedger.Format;

/// <summary>One ledger line that was read strictly. The payload is kept as parsed values; nothing here is trusted until <see cref="HashOk"/> and the chain say so.</summary>
public sealed record LedgerRecord(
    int Line, long Offset, int Length, int Sequence, string EntryId, string EntryType, string IdentityKey, string? DecisionId,
    IReadOnlyDictionary<string, object?> Payload, double Timestamp, string PrevHash, string EntryHash, string ComputedHash)
{
    public bool HashOk => string.Equals(EntryHash, ComputedHash, StringComparison.Ordinal);

    public string? Text(string key) => Payload.GetValueOrDefault(key) as string;

    public long? Whole(string key) => Payload.GetValueOrDefault(key) is BigInteger b && b >= long.MinValue && b <= long.MaxValue ? (long)b : null;

    public bool? Flag(string key) => Payload.GetValueOrDefault(key) as bool?;
}

public sealed record LedgerScanLimits(int MaxLineBytes = 64 * 1024, long MaxFileBytes = 256L * 1024 * 1024);

/// <summary>
/// Reads a whole ledger from bytes and checks the file, every record and the chain (Phase 7.3.3 section 6). It only reads. It continues after the first failure so one
/// report shows everything, and marks what comes later as conditional: later records never restore trust.
/// </summary>
public sealed class LedgerScan
{
    private static readonly string[] Fields =
        ["caused_by", "cluster_key", "decision_id", "entry_hash", "entry_id", "entry_type", "identity_key", "instance_id", "payload", "prev_hash", "schema_version", "sequence", "timestamp"];

    private static readonly HashSet<string> EntryTypes = new(StringComparer.Ordinal)
        { "MONITOR", "PRE_NODE", "VERIFICATION", "TERMINAL", "SPECIFICATION_UPDATE", "HUMAN_AUTHORISED_TRANSITION", "RE_ENABLEMENT" };

    private readonly List<Finding> _findings = [];
    private readonly List<LedgerRecord> _records = [];

    private LedgerScan(byte[] bytes)
    {
        SizeBytes = bytes.Length;
        Sha256 = Hashing.Sha256Hex(bytes);
    }

    public long SizeBytes { get; }

    public string Sha256 { get; }

    public int LineCount { get; private set; }

    public bool IsEmpty => SizeBytes == 0;

    public IReadOnlyList<LedgerRecord> Records => _records;

    public IReadOnlyList<Finding> Findings => _findings;

    public LedgerRecord? Tip => _records.Count > 0 ? _records[^1] : null;

    /// <summary>True only when every line was read and nothing at all is wrong. An empty file is not "clean": the caller must decide what empty means.</summary>
    public bool IsClean => !IsEmpty && _findings.All(f => f.Severity != FindingSeverity.Error);

    public Finding? FirstError => _findings.Where(f => f.Severity == FindingSeverity.Error).OrderBy(f => f.Line ?? int.MaxValue).FirstOrDefault();

    /// <param name="stop">Lets a reader that nobody waits for any more give up. It then throws and gives no result.</param>
    public static LedgerScan Read(byte[] bytes, LedgerScanLimits? limits = null, CancellationToken stop = default)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var scan = new LedgerScan(bytes) { _stop = stop };
        if (bytes.Length > 0)
        {
            scan.Run(bytes, limits ?? new LedgerScanLimits());
        }

        return scan;
    }

    /// <summary>Checks lines that were added after <paramref name="before"/> (null = the ledger was empty). Used by the writer to check exactly what an append left behind.</summary>
    public static LedgerScan ReadTail(byte[] added, LedgerRecord? before)
    {
        var scan = new LedgerScan(added) { _firstSequence = before is null ? 0 : before.Sequence + 1, _firstPrevHash = before?.EntryHash ?? Hashing.Genesis };
        if (added.Length > 0)
        {
            scan.Run(added, new LedgerScanLimits());
        }

        return scan;
    }

    /// <summary>Reads one complete line (with its line end) strictly by itself. Null when anything is wrong with it. The caller must check its place in the chain.</summary>
    public static LedgerRecord? ReadOne(byte[] line)
    {
        ArgumentNullException.ThrowIfNull(line);
        if (line.Length < 2 || line[^1] != (byte)'\n' || line.AsSpan(0, line.Length - 1).Contains((byte)'\n'))
        {
            return null;
        }

        var scan = new LedgerScan(line);
        var record = scan.ReadLine(line.AsSpan(0, line.Length - 1), 1, 0, partial: false, new LedgerScanLimits());
        return scan._findings.Any(f => f.Severity == FindingSeverity.Error) ? null : record;
    }

    private CancellationToken _stop;
    private int _firstSequence;
    private string _firstPrevHash = Hashing.Genesis;

    private void Error(string code, string property, int? line = null, long? sequence = null, string? expected = null, string? found = null) =>
        _findings.Add(new Finding(code, property, FindingSeverity.Error, line, sequence, null, expected, found, line is not null && _findings.Any(f => f.Severity == FindingSeverity.Error && f.Line < line)));

    private void Run(byte[] bytes, LedgerScanLimits limits)
    {
        try
        {
            _ = new UTF8Encoding(false, throwOnInvalidBytes: true).GetCharCount(bytes);
        }
        catch (DecoderFallbackException)
        {
            Error(Codes.EncodingInvalid, Property.File);
            return;
        }

        var start = 0;
        if (bytes.AsSpan().StartsWith(new byte[] { 0xEF, 0xBB, 0xBF }))
        {
            Error(Codes.BomPresent, Property.File);
            start = 3;
        }

        if (Array.IndexOf(bytes, (byte)'\r') >= 0)
        {
            Error(Codes.CrPresent, Property.File);
        }

        var complete = bytes[^1] == (byte)'\n';
        if (!complete)
        {
            Error(Codes.FinalNewlineMissing, Property.File);
        }

        string? previousHash = _firstPrevHash; // null = the previous line could not be read, so the link cannot be judged
        var entryIds = new HashSet<string>(StringComparer.Ordinal);
        var sequences = new HashSet<int>();
        double? lastTimestamp = null;
        while (start < bytes.Length)
        {
            _stop.ThrowIfCancellationRequested();
            var end = Array.IndexOf(bytes, (byte)'\n', start);
            var isLastPartial = end < 0;
            end = isLastPartial ? bytes.Length : end;
            LineCount++;
            var line = LineCount;
            var span = bytes.AsSpan(start, end - start);
            var record = ReadLine(span, line, start, isLastPartial, limits);
            start = end + 1;
            if (record is null)
            {
                previousHash = null;
                continue;
            }

            _records.Add(record);
            var expectedSequence = _firstSequence + line - 1;
            if (!record.HashOk)
            {
                Error(Codes.HashMismatch, Property.Chain, line, record.Sequence, record.ComputedHash, record.EntryHash);
            }

            if (record.Sequence != expectedSequence)
            {
                Error(expectedSequence == 0 ? Codes.GenesisInvalid : sequences.Contains(record.Sequence) ? Codes.SequenceDuplicate : record.Sequence > expectedSequence ? Codes.SequenceGap : Codes.SequenceOrder,
                    Property.Chain, line, record.Sequence, expectedSequence.ToString(System.Globalization.CultureInfo.InvariantCulture), record.Sequence.ToString(System.Globalization.CultureInfo.InvariantCulture));
            }

            if (previousHash is not null && record.PrevHash != previousHash)
            {
                Error(line == 1 ? Codes.GenesisInvalid : Codes.PrevHashMismatch, Property.Chain, line, record.Sequence, previousHash, record.PrevHash);
            }

            if (!entryIds.Add(record.EntryId))
            {
                Error(Codes.EntryIdDuplicate, Property.Chain, line, record.Sequence);
            }

            if (lastTimestamp > record.Timestamp)
            {
                _findings.Add(new Finding(Codes.TimestampRegression, Property.Chain, FindingSeverity.Note, line, record.Sequence));
            }

            lastTimestamp = record.Timestamp;
            sequences.Add(record.Sequence);
            previousHash = record.EntryHash;
        }
    }

    private LedgerRecord? ReadLine(ReadOnlySpan<byte> span, int line, int offset, bool partial, LedgerScanLimits limits)
    {
        if (span.Trim(" \t\r"u8).Length == 0)
        {
            Error(Codes.BlankLine, Property.File, line);
            return null;
        }

        if (span.Length > limits.MaxLineBytes)
        {
            Error(Codes.LineTooLong, Property.Record, line);
            return null;
        }

        Dictionary<string, object?> map;
        try
        {
            map = StrictJson.ParseObject(span);
        }
        catch (StrictFormatException ex)
        {
            Error(partial && ex.Code == Codes.JsonMalformed ? Codes.LineTruncated : ex.Code, Property.Record, line);
            return null;
        }

        var unknown = map.Keys.Except(Fields, StringComparer.Ordinal).Any();
        var missing = Fields.Except(map.Keys, StringComparer.Ordinal).ToList();
        if (unknown)
        {
            Error(Codes.FieldUnknown, Property.Record, line);
        }

        if (missing.Count > 0)
        {
            Error(Codes.FieldMissing, Property.Record, line, null, missing[0]);
        }

        if (unknown || missing.Count > 0)
        {
            return null;
        }

        if (map["sequence"] is not BigInteger sequence || map["entry_id"] is not string { Length: > 0 } entryId || map["entry_type"] is not string entryType
            || map["identity_key"] is not string { Length: > 0 } identity || map["schema_version"] is not string schema || map["payload"] is not Dictionary<string, object?> payload
            || map["timestamp"] is not double timestamp || map["prev_hash"] is not string prev || !Hashing.IsHash(prev) || map["entry_hash"] is not string hash || !Hashing.IsHash(hash)
            || new[] { "cluster_key", "instance_id", "decision_id", "caused_by" }.Any(k => map[k] is not (null or string)))
        {
            Error(Codes.TypeInvalid, Property.Record, line);
            return null;
        }

        if (sequence < 0 || sequence > int.MaxValue)
        {
            Error(sequence < 0 ? Codes.TypeInvalid : Codes.NumberOutOfRange, Property.Record, line);
            return null;
        }

        if (timestamp is < 0 or >= 253_402_300_800) // outside the years 1970 to 9999 it is not a time at all
        {
            Error(Codes.NumberOutOfRange, Property.Record, line, (long)sequence);
            return null;
        }

        if (!EntryTypes.Contains(entryType))
        {
            Error(Codes.EntryTypeUnknown, Property.Record, line, (long)sequence);
        }

        if (schema != "1.0")
        {
            Error(Codes.SchemaUnsupported, Property.Record, line, (long)sequence);
        }

        // The stored text should be the usual layout of these values. A different layout does not change what was hashed, so it is a note, not damage (7.3.3 section 6.2).
        if (!span.SequenceEqual(CanonicalJson.StoredForm(map)))
        {
            _findings.Add(new Finding(Codes.NonCanonicalLine, Property.Record, FindingSeverity.Note, line, (long)sequence));
        }

        var hashed = new Dictionary<string, object?>(map, StringComparer.Ordinal);
        hashed.Remove("entry_hash");
        return new LedgerRecord(line, offset, span.Length, (int)sequence, entryId, entryType, identity, map["decision_id"] as string, payload, timestamp, prev, hash, CanonicalJson.Hash(hashed));
    }
}

public enum LedgerFileState
{
    Absent,
    Unreadable,
    Empty,
    Populated,
    NotAFile,
}

/// <summary>The bytes of a ledger at one moment. Reading never creates, locks out or changes the file.</summary>
public sealed record LedgerSnapshot(LedgerFileState State, byte[] Bytes, string? FailureCode)
{
    public static LedgerSnapshot Take(string path, LedgerScanLimits? limits = null)
    {
        limits ??= new LedgerScanLimits();
        if (Directory.Exists(path))
        {
            return new(LedgerFileState.NotAFile, [], Codes.PathInvalid);
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length > limits.MaxFileBytes)
            {
                return new(LedgerFileState.Unreadable, [], Codes.TooLarge);
            }

            var bytes = new byte[stream.Length];
            stream.ReadExactly(bytes);
            return new(bytes.Length == 0 ? LedgerFileState.Empty : LedgerFileState.Populated, bytes, null);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return new(LedgerFileState.Absent, [], Codes.FileMissing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return new(LedgerFileState.Unreadable, [], Codes.OpenDenied);
        }
    }
}
