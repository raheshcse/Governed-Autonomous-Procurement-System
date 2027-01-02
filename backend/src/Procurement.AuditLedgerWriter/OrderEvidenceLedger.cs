using System.Text;
using AuditLedger.Format;
using SuperSemantics.Vsl;

namespace Procurement.AuditLedgerWriter;

/// <summary>Signs and checks the small statements of the order workflow (ledger checkpoints and approval decisions).</summary>
public interface IOrderSigner
{
    string KeyId { get; }

    byte[] Sign(byte[] data);

    /// <summary>False for an unknown key id, a wrong signature or anything that cannot be read. Never throws for bad input.</summary>
    bool Verify(string keyId, byte[] data, byte[] signature);
}

/// <summary>Where the order evidence ledger and its checkpoint are. The two are deliberately separate files, ideally on separate storage.</summary>
public sealed record OrderLedgerSettings(string LedgerPath, string CheckpointPath, TimeSpan LockTimeout);

/// <summary>Why the order ledger was not written or could not be trusted. The code is safe to show; it names no path and holds no data.</summary>
public sealed class OrderLedgerException(string code) : Exception("The order evidence ledger cannot be used (" + code + ").")
{
    public string Code { get; } = code;
}

public static class OrderLedgerCodes
{
    public const string Busy = "LEDGER_BUSY";
    public const string Missing = "LEDGER_MISSING";
    public const string Unreadable = "LEDGER_UNREADABLE";
    public const string Invalid = "LEDGER_INVALID";
    public const string Truncated = "LEDGER_TRUNCATED";
    public const string UnexpectedEntries = "LEDGER_UNEXPECTED_ENTRIES";
    public const string CheckpointMissing = "CHECKPOINT_MISSING";
    public const string CheckpointInvalid = "CHECKPOINT_INVALID";
    public const string PayloadInvalid = "LEDGER_PAYLOAD_INVALID";
    public const string AppendFailed = "LEDGER_APPEND_FAILED";
    public const string NothingRecorded = "NOTHING_RECORDED_YET";
}

/// <summary>One stored entry, as read back from the file.</summary>
public sealed record OrderLedgerEntry(string EntryId, int Sequence, string EntryHash, IReadOnlyDictionary<string, object?> Payload, string PreviousHash);

/// <summary>The result of checking the whole order ledger. <see cref="Sound"/> is true only if every check actually ran and passed.</summary>
public sealed record OrderLedgerVerification(bool Sound, string? Problem, int Entries, long? CheckpointSequence, string? CheckpointSigner);

/// <summary>
/// The order evidence ledger: a VerbaLedger JSONL file of its own, written only through this class. SuperSemantics.Vsl 0.2.0 is used unchanged; these protections are added here
/// because the library does not have them: strict validation of what is written, a complete chain check before every append, a signed checkpoint kept apart from the ledger
/// (so cut-off entries are noticed), refusal of a missing or wrongly placed file, duplicate protection by event id, and a lock with a time limit.
/// It is evidence that can show tampering. It is not tamper-proof: somebody who controls the files and the signing key can rewrite both.
/// </summary>
public sealed class OrderEvidenceLedger(OrderLedgerSettings settings, IOrderSigner signer, TimeProvider time)
{
    public const string PayloadSchema = "order-event/1";

    /// <summary>
    /// Events of a request for a recommendation, which may never become an order. They are in the same chain and under the same checkpoint, but have a schema and a reference of their
    /// own, so that no request is ever read as an order. Entries of orders are written exactly as before.
    /// </summary>
    public const string RequestPayloadSchema = "request-event/1";

    /// <summary>How the reference of a request begins. An order number begins with "PO-".</summary>
    public const string RequestPrefix = "REQ-";
    private const string CheckpointSchema = "order-checkpoint/1";
    private const int MaxTextLength = 200;
    private const int MaxCheckpointBytes = 64 * 1024;

    /// <summary>Every key a payload may have. Anything else is refused: free text stays in the database and only its hash comes here.</summary>
    private static readonly HashSet<string> AllowedKeys = new(StringComparer.Ordinal)
    {
        "schema", "ledgerId", "eventId", "eventType", "orderNumber", "orderVersion", "snapshotHash", "actorId", "actorRole", "outcome", "reasonCode", "correlationId", "decisionId", "occurredAt", "recordHash",
    };

    /// <summary>The same for a request. Department and cost centre are part of the entry, because they decide which Auditor may see it, also when the database has lost the row.</summary>
    private static readonly HashSet<string> AllowedRequestKeys = new(StringComparer.Ordinal)
    {
        "schema", "ledgerId", "eventId", "eventType", "requestId", "department", "costCentre", "productId", "supplierId", "snapshotHash", "actorId", "actorRole", "outcome", "reasonCode", "correlationId",
        "decisionId", "occurredAt", "recordHash",
    };

    private readonly SemaphoreSlim _turn = new(1, 1);
    private readonly VerifiedLedger _verified = new();

    private sealed record Checkpoint(string LedgerId, long Sequence, string EntryHash, IReadOnlyList<string> Pending, string SignerKeyId);

    /// <summary>
    /// Appends the events of one change, after checking everything that is already there. An event whose id is already stored is not written again.
    /// <paramref name="highestKnownSequence"/> is the highest sequence the database has seen, or null if it has seen none: it is a third witness against a cut-off or replaced file.
    /// Throws <see cref="OrderLedgerException"/> and writes nothing if the ledger cannot be trusted.
    /// </summary>
    /// <param name="subject">What the events are about: an order number, or the reference of a request (see <see cref="RequestPrefix"/>).</param>
    public async Task<IReadOnlyList<OrderLedgerEntry>> AppendAsync(string subject, IReadOnlyList<IReadOnlyDictionary<string, object?>> payloads, long? highestKnownSequence, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(subject);
        ArgumentNullException.ThrowIfNull(payloads);
        var isRequest = IsRequest(subject);
        foreach (var payload in payloads)
        {
            Validate(payload, isRequest ? AllowedRequestKeys : AllowedKeys);
        }

        if (!await _turn.WaitAsync(settings.LockTimeout, cancellationToken).ConfigureAwait(false))
        {
            throw new OrderLedgerException(OrderLedgerCodes.Busy);
        }

        try
        {
            using var gate = TakeGate() ?? throw new OrderLedgerException(OrderLedgerCodes.Busy);
            var checkpoint = Open(highestKnownSequence, mayInitialise: true);
            var stored = EntriesOf(subject).ToDictionary(e => (string)e.Payload["eventId"]!, StringComparer.Ordinal);
            var result = new List<OrderLedgerEntry>();
            var wanted = new List<Dictionary<string, object?>>();
            foreach (var payload in payloads)
            {
                if (stored.TryGetValue((string)payload["eventId"]!, out var already))
                {
                    result.Add(already);
                    continue;
                }

                wanted.Add(new Dictionary<string, object?>(payload, StringComparer.Ordinal)
                {
                    ["schema"] = isRequest ? RequestPayloadSchema : PayloadSchema, ["ledgerId"] = checkpoint.LedgerId, [isRequest ? "requestId" : "orderNumber"] = subject,
                });
            }

            if (wanted.Count == 0)
            {
                return result;
            }

            // First say, under signature, which events are about to be written. After a crash, only these may be found beyond the checkpoint.
            var pending = wanted.Select(p => (string)p["eventId"]!).ToList();
            Save(checkpoint with { Pending = [.. checkpoint.Pending, .. pending] });
            foreach (var payload in wanted)
            {
                var before = _verified.Count;
                try
                {
                    new VerbaLedger(new JsonlLedgerStore(settings.LedgerPath, fsync: true)).Write(LedgerEntryType.Monitor, isRequest ? "recommendation-workflow" : "order-workflow", decisionId: subject, payload: payload);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new OrderLedgerException(OrderLedgerCodes.AppendFailed);
                }

                // Read back what is really in the file; the library's own answer is not believed.
                var check = _verified.Check(settings.LedgerPath);
                var written = check is { IsClean: true } && _verified.Count == before + 1 ? EntriesOf(subject).LastOrDefault() : null;
                if (written is null || !Equals(written.Payload.GetValueOrDefault("eventId"), payload["eventId"]))
                {
                    throw new OrderLedgerException(OrderLedgerCodes.AppendFailed);
                }

                result.Add(written);
            }

            var tip = _verified.Tip!;
            Save(checkpoint with { Sequence = tip.Sequence, EntryHash = tip.EntryHash, Pending = [] });
            return result;
        }
        finally
        {
            _turn.Release();
        }
    }

    /// <summary>Checks the whole ledger against its checkpoint once and returns the entries of the named orders. Writes nothing.</summary>
    /// <param name="withRequests">Also returns the entries of every request. The ledger names them itself: a request without an order has nothing else that would, once its rows are gone.</param>
    public async Task<(OrderLedgerVerification Verification, IReadOnlyDictionary<string, IReadOnlyList<OrderLedgerEntry>> Entries)> ReadAsync(
        IReadOnlyCollection<string> orderNumbers, long? highestKnownSequence, CancellationToken cancellationToken = default, bool withRequests = false)
    {
        ArgumentNullException.ThrowIfNull(orderNumbers);
        var none = new Dictionary<string, IReadOnlyList<OrderLedgerEntry>>(StringComparer.Ordinal);
        if (!await _turn.WaitAsync(settings.LockTimeout, cancellationToken).ConfigureAwait(false))
        {
            return (new OrderLedgerVerification(false, OrderLedgerCodes.Busy, 0, null, null), none);
        }

        try
        {
            if (!File.Exists(settings.LedgerPath) && !File.Exists(settings.CheckpointPath) && highestKnownSequence is null)
            {
                return (new OrderLedgerVerification(false, OrderLedgerCodes.NothingRecorded, 0, null, null), none); // nothing to verify is not "verified"
            }

            using var gate = TakeGate() ?? throw new OrderLedgerException(OrderLedgerCodes.Busy);
            var checkpoint = Open(highestKnownSequence, mayInitialise: false);
            var entries = orderNumbers.Concat(withRequests ? _verified.Decisions.Where(IsRequest) : []).Distinct(StringComparer.Ordinal).ToDictionary(n => n, EntriesOf, StringComparer.Ordinal);
            return (new OrderLedgerVerification(true, null, _verified.Count, checkpoint.Sequence, checkpoint.SignerKeyId), entries);
        }
        catch (OrderLedgerException ex)
        {
            return (new OrderLedgerVerification(false, ex.Code, 0, null, null), none);
        }
        finally
        {
            _turn.Release();
        }
    }

    public static bool IsRequest(string subject) => subject.StartsWith(RequestPrefix, StringComparison.Ordinal);

    private IDisposable? TakeGate()
    {
        try
        {
            EnsureFolder(settings.LedgerPath);
            EnsureFolder(settings.CheckpointPath);
            return DurableFile.TakeGate(settings.LedgerPath + ".gate", settings.LockTimeout);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new OrderLedgerException(OrderLedgerCodes.Unreadable);
        }
    }

    private static void EnsureFolder(string file)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(file))!;
        if (!Directory.Exists(folder))
        {
            Directory.CreateDirectory(folder);
        }
    }

    /// <summary>Loads the checkpoint and checks the ledger against it and against the database's witness.</summary>
    private Checkpoint Open(long? highestKnownSequence, bool mayInitialise)
    {
        var ledgerExists = File.Exists(settings.LedgerPath);
        if (!File.Exists(settings.CheckpointPath))
        {
            // Only a brand new installation may start a ledger: otherwise a wrong path would quietly begin an empty one that "verifies".
            if (!mayInitialise || ledgerExists || highestKnownSequence is not null)
            {
                throw new OrderLedgerException(OrderLedgerCodes.CheckpointMissing);
            }

            var first = new Checkpoint(Guid.NewGuid().ToString("N"), -1, Hashing.Genesis, [], signer.KeyId);
            Save(first);
            return first;
        }

        var checkpoint = Load();
        if (!ledgerExists)
        {
            if (checkpoint.Sequence >= 0 || highestKnownSequence is not null)
            {
                throw new OrderLedgerException(OrderLedgerCodes.Missing);
            }

            _verified.Check(settings.LedgerPath); // forgets anything remembered from an earlier file
            return checkpoint;
        }

        var check = _verified.Check(settings.LedgerPath);
        if (check.State is LedgerFileState.Unreadable or LedgerFileState.NotAFile or LedgerFileState.Absent)
        {
            throw new OrderLedgerException(OrderLedgerCodes.Unreadable);
        }

        if (!check.IsClean)
        {
            throw new OrderLedgerException(OrderLedgerCodes.Invalid);
        }

        if (!_verified.TipFits(new KnownTip(checkpoint.LedgerId, checkpoint.Sequence, checkpoint.EntryHash, 0)) || highestKnownSequence >= _verified.Count)
        {
            throw new OrderLedgerException(OrderLedgerCodes.Truncated);
        }

        var beyond = _verified.Count - 1 - checkpoint.Sequence;
        if (beyond > 0)
        {
            var records = Records((int)checkpoint.Sequence + 1);
            if (records.Any(r => !checkpoint.Pending.Contains(r.Text("eventId") ?? string.Empty, StringComparer.Ordinal)))
            {
                throw new OrderLedgerException(OrderLedgerCodes.UnexpectedEntries);
            }
        }

        return checkpoint;
    }

    private IReadOnlyList<LedgerRecord> Records(int fromSequence)
    {
        var snapshot = LedgerSnapshot.Take(settings.LedgerPath);
        return snapshot.FailureCode is null ? LedgerScan.Read(snapshot.Bytes).Records.Where(r => r.Sequence >= fromSequence).ToList() : throw new OrderLedgerException(OrderLedgerCodes.Unreadable);
    }

    private IReadOnlyList<OrderLedgerEntry> EntriesOf(string subject)
    {
        if (!File.Exists(settings.LedgerPath))
        {
            return [];
        }

        var records = _verified.RecordsOf(subject) ?? throw new OrderLedgerException(OrderLedgerCodes.Unreadable);
        return records.Select(r => new OrderLedgerEntry(r.EntryId, r.Sequence, r.EntryHash, r.Payload, r.PrevHash)).Where(e => e.Payload.GetValueOrDefault("eventId") is string).ToList();
    }

    private Checkpoint Load()
    {
        try
        {
            var bytes = DurableFile.ReadShared(settings.CheckpointPath);
            if (bytes.Length > MaxCheckpointBytes)
            {
                throw new OrderLedgerException(OrderLedgerCodes.CheckpointInvalid);
            }

            var map = StrictJson.ParseObject(bytes);
            var signature = Convert.FromBase64String((string)map["signature"]!);
            map.Remove("signature");
            var keyId = (string)map["signerKeyId"]!;
            if ((string)map["schema"]! != CheckpointSchema || !signer.Verify(keyId, CanonicalJson.Bytes(map), signature))
            {
                throw new OrderLedgerException(OrderLedgerCodes.CheckpointInvalid);
            }

            return new Checkpoint((string)map["ledgerId"]!, (long)(System.Numerics.BigInteger)map["sequence"]!, (string)map["entryHash"]!, ((List<object?>)map["pending"]!).Select(p => (string)p!).ToList(), keyId);
        }
        catch (Exception ex) when (ex is StrictFormatException or InvalidCastException or KeyNotFoundException or FormatException or NullReferenceException or OverflowException)
        {
            throw new OrderLedgerException(OrderLedgerCodes.CheckpointInvalid);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new OrderLedgerException(OrderLedgerCodes.Unreadable);
        }
    }

    private void Save(Checkpoint checkpoint)
    {
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schema"] = CheckpointSchema, ["ledgerId"] = checkpoint.LedgerId, ["sequence"] = checkpoint.Sequence, ["entryHash"] = checkpoint.EntryHash,
            ["pending"] = checkpoint.Pending.Select(object? (p) => p).ToList(), ["recordedAt"] = Times.Text(time.GetUtcNow()), ["signerKeyId"] = signer.KeyId,
        };
        body["signature"] = Convert.ToBase64String(signer.Sign(CanonicalJson.Bytes(body)));
        try
        {
            var temporary = settings.CheckpointPath + ".new";
            using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(Encoding.ASCII.GetBytes(CanonicalJson.Text(body) + "\n"));
                stream.Flush(flushToDisk: true);
            }

            File.Move(temporary, settings.CheckpointPath, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new OrderLedgerException(OrderLedgerCodes.AppendFailed);
        }
    }

    /// <summary>The library accepts values it cannot verify afterwards (not-a-number, broken Unicode). Nothing of that kind gets as far as the library.</summary>
    private static void Validate(IReadOnlyDictionary<string, object?> payload, HashSet<string> allowedKeys)
    {
        foreach (var (key, value) in payload)
        {
            var good = allowedKeys.Contains(key) && value switch
            {
                null => true,
                long or int => true,
                string text => text.Length <= MaxTextLength && IsPlainText(text),
                _ => false, // no floating point numbers, no nested values
            };
            if (!good)
            {
                throw new OrderLedgerException(OrderLedgerCodes.PayloadInvalid);
            }
        }

        if (payload.GetValueOrDefault("eventId") is not string { Length: > 0 })
        {
            throw new OrderLedgerException(OrderLedgerCodes.PayloadInvalid);
        }
    }

    private static bool IsPlainText(string text)
    {
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsControl(c) || (char.IsSurrogate(c) && !(char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[++i]))))
            {
                return false;
            }
        }

        return true;
    }
}
