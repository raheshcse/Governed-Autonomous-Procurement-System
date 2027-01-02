using System.Security.Cryptography;
using AuditLedger.Format;

namespace Procurement.AuditLedgerWriter;

/// <summary>What the writer needs to know about a ledger it has just checked completely.</summary>
internal sealed record LedgerCheck(LedgerFileState State, string? FailureCode, long SizeBytes, string Sha256, Finding? FirstError)
{
    public bool IsClean => FirstError is null;
}

/// <summary>
/// Checks the whole ledger before each write without reading old records again in detail when that cannot change the answer.
/// Every byte of the file is still read each time. The part that was checked completely before is compared by SHA-256 with what was checked then: if it is the same bytes, the
/// strict check would give the same result, so only the new lines are parsed. If anything differs, or the file is shorter, everything remembered is thrown away and the whole
/// file goes through the strict check again. Nothing is remembered outside this process, and a ledger with any error is never remembered.
/// The independent verifier does not use this class.
/// </summary>
internal sealed class VerifiedLedger
{
    private readonly record struct Place(long Offset, int Length, int Sequence);

    private readonly LedgerScanLimits _limits = new();
    private readonly HashSet<string> _entryIds = new(StringComparer.Ordinal);
    private readonly List<string> _hashes = []; // entry hash by sequence
    private readonly Dictionary<string, List<Place>> _byDecision = new(StringComparer.Ordinal);
    private string _path = string.Empty;
    private long _size;
    private byte[] _sha = SHA256.HashData([]);
    private LedgerRecord? _tip;

    /// <summary>How many times the whole file had to go through the strict check. For tests and measurements.</summary>
    public int FullChecks { get; private set; }

    public LedgerRecord? Tip => _tip;

    public int Count => _hashes.Count;

    /// <summary>Every decision id that a record names.</summary>
    public IReadOnlyCollection<string> Decisions => _byDecision.Keys;

    /// <summary>The same rule as <see cref="GovernanceAuditLedgerWriter.TipFits"/>, for the ledger that was checked last.</summary>
    public bool TipFits(KnownTip tip) => tip.Sequence < 0 || (tip.Sequence < _hashes.Count && _hashes[(int)tip.Sequence] == tip.EntryHash);

    /// <param name="stop">For the warm-up only: a real write is never interrupted.</param>
    public LedgerCheck Check(string path, CancellationToken stop = default)
    {
        if (Directory.Exists(path))
        {
            Forget();
            return Failed(LedgerFileState.NotAFile, Codes.PathInvalid);
        }

        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, bufferSize: 0);
            var length = stream.Length;
            if (length > _limits.MaxFileBytes)
            {
                Forget();
                return Failed(LedgerFileState.Unreadable, Codes.TooLarge);
            }

            if (_size > 0 && path == _path && length >= _size)
            {
                using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = new byte[1024 * 1024];
                for (var left = _size; left > 0;)
                {
                    var part = buffer.AsSpan(0, (int)Math.Min(left, buffer.Length));
                    stream.ReadExactly(part);
                    hash.AppendData(part);
                    left -= part.Length;
                    stop.ThrowIfCancellationRequested();
                }

                if (hash.GetCurrentHash().AsSpan().SequenceEqual(_sha))
                {
                    var added = new byte[length - _size];
                    stream.ReadExactly(added);
                    hash.AppendData(added);
                    var sha = hash.GetCurrentHash();
                    var tail = LedgerScan.ReadTail(added, _tip);
                    if (added.Length == 0 || (tail.IsClean && tail.Records.All(r => !_entryIds.Contains(r.EntryId))))
                    {
                        Remember(tail.Records, _size, length, sha, path);
                        return new(LedgerFileState.Populated, null, length, Convert.ToHexStringLower(sha), null);
                    }

                    // Something is wrong with the new lines. The complete check below names it with the right line number.
                }
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            Forget();
            return Failed(LedgerFileState.Absent, Codes.FileMissing);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            Forget();
            return Failed(LedgerFileState.Unreadable, Codes.OpenDenied);
        }

        Forget();
        var snapshot = LedgerSnapshot.Take(path, _limits);
        if (snapshot.FailureCode is not null)
        {
            return Failed(snapshot.State, snapshot.FailureCode);
        }

        FullChecks++;
        var scan = LedgerScan.Read(snapshot.Bytes, _limits, stop);
        if (scan.IsClean)
        {
            Remember(scan.Records, 0, snapshot.Bytes.LongLength, Convert.FromHexString(scan.Sha256), path);
        }

        return new(snapshot.State, null, scan.SizeBytes, scan.Sha256, scan.FirstError);
    }

    /// <summary>
    /// Every record that names this decision, in ledger order, read again from the file. Null when the file no longer holds what was checked a moment ago.
    /// </summary>
    public IReadOnlyList<LedgerRecord>? RecordsOf(string decisionId)
    {
        if (!_byDecision.TryGetValue(decisionId, out var places))
        {
            return [];
        }

        try
        {
            using var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            var list = new List<LedgerRecord>();
            foreach (var place in places)
            {
                var line = new byte[place.Length + 1];
                stream.Seek(place.Offset, SeekOrigin.Begin);
                stream.ReadExactly(line);
                var read = LedgerScan.ReadOne(line);
                if (read is null || !read.HashOk || read.Sequence != place.Sequence || read.EntryHash != _hashes[place.Sequence])
                {
                    return null;
                }

                list.Add(read);
            }

            return list;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static LedgerCheck Failed(LedgerFileState state, string code) => new(state, code, 0, LedgerCustody.NoFingerprint, null);

    private void Remember(IReadOnlyList<LedgerRecord> records, long offset, long size, byte[] sha, string path)
    {
        foreach (var r in records)
        {
            _entryIds.Add(r.EntryId);
            _hashes.Add(r.EntryHash);
            foreach (var id in new[] { r.DecisionId, r.Text("governanceDecisionId") }.OfType<string>().Distinct(StringComparer.Ordinal))
            {
                if (!_byDecision.TryGetValue(id, out var places))
                {
                    _byDecision[id] = places = [];
                }

                places.Add(new Place(offset + r.Offset, r.Length, r.Sequence));
            }

            _tip = r;
        }

        (_size, _sha, _path) = (size, sha, path);
    }

    private void Forget()
    {
        _entryIds.Clear();
        _hashes.Clear();
        _byDecision.Clear();
        (_path, _size, _sha, _tip) = (string.Empty, 0, SHA256.HashData([]), null);
    }
}
