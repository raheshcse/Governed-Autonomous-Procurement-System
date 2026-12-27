using System.Text;
using AuditLedger.Format;

namespace Procurement.AuditLedgerWriter;

/// <summary>Where the ledger and its custody files live. The custody folder must not be the ledger's own folder.</summary>
public sealed class AuditLedgerOptions
{
    public const string SectionName = "GovernanceAudit:Ledger";

    /// <summary>Off by default. The writer exists for development until the Project Owner approves the Phase 7.3.3 decisions it is built on.</summary>
    public bool Enabled { get; set; }

    public string LedgerPath { get; set; } = string.Empty;

    /// <summary>Holds the ledger identity, the quarantine record and the last known tip.</summary>
    public string CustodyFolder { get; set; } = string.Empty;

    /// <summary>The verifier's latest report. When it exists and says the ledger is not sound, the writer stops. Empty = not used.</summary>
    public string VerifierReportPath { get; set; } = string.Empty;

    /// <summary>No new append begins after this time. It is shorter than the recorder's total limit, so the answer usually arrives in time.</summary>
    public TimeSpan AttemptLimit { get; set; } = TimeSpan.FromMilliseconds(1200);

    public TimeSpan GateLimit { get; set; } = TimeSpan.FromMilliseconds(500);

    public int QueueLimit { get; set; } = 64;

    /// <summary>A label in the ledger. It is not proof of who wrote anything.</summary>
    public string IdentityLabel { get; set; } = "governance-audit-writer";
}

/// <summary>Made once by the authorised set-up command, before the ledger file exists. The writer refuses any ledger that has no such record.</summary>
public sealed record LedgerIdentity(string LedgerId, string LedgerPath, DateTimeOffset CreatedAt, string? PredecessorLedgerId, string? PredecessorSha256, long? PredecessorTipSequence, string? PredecessorState);

/// <summary>Why the ledger may not be written. It survives a restart and only the operator tool can lift it, with a signed human decision.</summary>
public sealed record QuarantineRecord(string LedgerId, string ReasonCode, string? DetailCode, DateTimeOffset Since, long SizeBytes, string Sha256, bool LedgerDamaged);

/// <summary>The end of the ledger after this writer's last good append. It lets the writer notice that entries were cut off the end, which a hash chain alone cannot show.</summary>
public sealed record KnownTip(string LedgerId, long Sequence, string EntryHash, long SizeBytes);

/// <summary>What the writer has taken from the verifier's reports. <c>Source</c> is the folder and the ledger id.</summary>
internal sealed record ReportState(string Source, int Read, string LastSha256, string LastStartedAt, IReadOnlyDictionary<string, string> Stops);

public sealed class CustodyException(string message) : Exception(message);

/// <summary>Reads and writes the small custody files. A file that exists but cannot be read is an error, never "not there".</summary>
public sealed class LedgerCustody
{
    /// <summary>Stands where a SHA-256 would be, when there was no file to take it from. The fingerprint of "nothing" would look like a real one.</summary>
    public const string NoFingerprint = "none";

    private readonly string _folder;

    public LedgerCustody(string folder)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(folder);
        _folder = Path.GetFullPath(folder);
    }

    public string IdentityPath => Path.Combine(_folder, "ledger-identity.json");

    public string QuarantinePath => Path.Combine(_folder, "ledger-quarantine.json");

    public string TipPath => Path.Combine(_folder, "ledger-known-tip.json");

    public string GatePath => Path.Combine(_folder, "ledger-writer.gate");

    /// <summary>Every quarantine ever placed or lifted, one line each. Nothing is removed from it.</summary>
    public string HistoryPath => Path.Combine(_folder, "ledger-custody-history.jsonl");

    public LedgerIdentity? Identity() => Read(IdentityPath, m => new LedgerIdentity(
        Text(m, "ledgerId"), Text(m, "ledgerPath"), Times.Parse(Text(m, "createdAt")), m["predecessorLedgerId"] as string, m["predecessorSha256"] as string, Whole(m, "predecessorTipSequence"), m["predecessorState"] as string));

    public QuarantineRecord? Quarantine() => Read(QuarantinePath, m => new QuarantineRecord(
        Text(m, "ledgerId"), Text(m, "reasonCode"), m["detailCode"] as string, Times.Parse(Text(m, "since")), Whole(m, "sizeBytes") ?? 0, Text(m, "sha256"), m["ledgerDamaged"] is true));

    /// <summary>The fingerprint of the present quarantine. An incident must name it before people may authorise lifting exactly this quarantine.</summary>
    public string? QuarantineDigest() => Quarantine() is null ? null : Hashing.Sha256Hex(DurableFile.ReadShared(QuarantinePath));

    public KnownTip? Tip() => Read(TipPath, m => new KnownTip(Text(m, "ledgerId"), Whole(m, "sequence") ?? -1, Text(m, "entryHash"), Whole(m, "sizeBytes") ?? 0));

    internal void SaveTip(KnownTip tip) => Write(TipPath, new() { ["ledgerId"] = tip.LedgerId, ["sequence"] = tip.Sequence, ["entryHash"] = tip.EntryHash, ["sizeBytes"] = tip.SizeBytes });

    private static Dictionary<string, object?> Body(QuarantineRecord q) => new()
    {
        ["ledgerId"] = q.LedgerId, ["reasonCode"] = q.ReasonCode, ["detailCode"] = q.DetailCode, ["since"] = Times.Text(q.Since), ["sizeBytes"] = q.SizeBytes, ["sha256"] = q.Sha256, ["ledgerDamaged"] = q.LedgerDamaged,
    };

    /// <summary>What the writer has taken from the verifier's reports: up to which report, and which properties are stopped. Kept here, so it survives a restart and the loss of the reports.</summary>
    internal ReportState? ReportState() => Read(ReportStatePath, m => new ReportState(Text(m, "source"), (int)(Whole(m, "read") ?? throw new KeyNotFoundException("read")), Text(m, "lastSha256"), Text(m, "lastStartedAt"),
        ((Dictionary<string, object?>)(m["stops"] ?? throw new KeyNotFoundException("stops"))).ToDictionary(p => p.Key, p => p.Value is string v && v.Contains('|') ? v : throw new KeyNotFoundException(p.Key), StringComparer.Ordinal)));

    internal void SaveReportState(ReportState s) => Write(ReportStatePath, new()
    {
        ["source"] = s.Source, ["read"] = (long)s.Read, ["lastSha256"] = s.LastSha256, ["lastStartedAt"] = s.LastStartedAt, ["stops"] = s.Stops.ToDictionary(p => p.Key, p => (object?)p.Value),
    });

    /// <summary>True when a verifier report has stopped writing to this ledger and no newer one has released it yet, as far as the writer has read them.</summary>
    public bool IsStoppedByReport(string ledgerId) => ReportState() is { Stops.Count: > 0 } s && s.Source.EndsWith("|" + ledgerId, StringComparison.Ordinal);

    public string ReportStatePath => Path.Combine(_folder, "ledger-report-state.json");

    /// <summary>Places a quarantine. The first reason stays: a later problem is added to the history but does not replace it.</summary>
    public void PlaceQuarantine(QuarantineRecord q)
    {
        var body = Body(q);
        if (!File.Exists(QuarantinePath))
        {
            Write(QuarantinePath, body);
        }

        History("QUARANTINE_PLACED", body);
    }

    /// <summary>
    /// For a restore. Unlike <see cref="PlaceQuarantine"/> this replaces a quarantine that is there, so approvals given for the old one do not fit any more. The old one stays in the
    /// history, and a ledger that was called damaged stays damaged.
    /// </summary>
    public void ReplaceQuarantineAfterRestore(QuarantineRecord q)
    {
        if (File.Exists(QuarantinePath))
        {
            try
            {
                q = q with { LedgerDamaged = q.LedgerDamaged || Quarantine()!.LedgerDamaged };
            }
            catch (CustodyException)
            {
                q = q with { LedgerDamaged = true };
            }

            History("QUARANTINE_REPLACED", new() { ["quarantine"] = Convert.ToBase64String(DurableFile.ReadShared(QuarantinePath)) });
        }

        var body = Body(q);
        Write(QuarantinePath, body);
        History("QUARANTINE_PLACED", body);
    }

    /// <summary>For the operator tool only, after it has checked a signed human decision.</summary>
    public void LiftQuarantine(string authorisation, DateTimeOffset at)
    {
        History("QUARANTINE_LIFTED", new() { ["authorisation"] = authorisation, ["at"] = Times.Text(at), ["quarantine"] = Encoding.UTF8.GetString(DurableFile.ReadShared(QuarantinePath)) });
        File.Delete(QuarantinePath);
    }

    /// <summary>
    /// Sets up a new, empty ledger. Refuses to touch an existing file or an existing identity, unless this is a successor: then the old identity goes to the history first and
    /// the old ledger file is left exactly as it is.
    /// </summary>
    public LedgerIdentity Initialise(string ledgerId, string ledgerPath, DateTimeOffset now, string? successorAuthorisation = null)
    {
        ledgerPath = Path.GetFullPath(ledgerPath);
        if (DurableFile.LiesIn(ledgerPath, _folder))
        {
            throw new CustodyException("The custody folder must not be the ledger's folder.");
        }

        if (!System.Text.RegularExpressions.Regex.IsMatch(ledgerId, @"^[A-Za-z0-9._-]{1,64}\z"))
        {
            throw new CustodyException("The ledger id is not in the allowed form.");
        }

        Directory.CreateDirectory(_folder);
        using var gate = DurableFile.TakeGate(GatePath, TimeSpan.FromSeconds(10)) ?? throw new CustodyException("The ledger is in use.");
        if (File.Exists(ledgerPath))
        {
            throw new CustodyException("A file already exists at the ledger path. A ledger is never started over an existing file.");
        }

        var old = Identity();
        LedgerIdentity identity;
        if (old is null)
        {
            identity = new LedgerIdentity(ledgerId, ledgerPath, now, null, null, null, null);
        }
        else
        {
            if (successorAuthorisation is null)
            {
                throw new CustodyException("A ledger is already set up. A successor needs a signed human decision.");
            }

            if (old.LedgerId == ledgerId)
            {
                throw new CustodyException("A successor ledger needs a new ledger id.");
            }

            var snapshot = LedgerSnapshot.Take(old.LedgerPath);
            identity = new LedgerIdentity(ledgerId, ledgerPath, now, old.LedgerId, snapshot.FailureCode is null ? Hashing.Sha256Hex(snapshot.Bytes) : null, ReadableTip()?.Sequence, snapshot.State.ToString()); // no fingerprint for a file that could not be read
            History("SUCCESSOR_AUTHORISED", new() { ["authorisation"] = successorAuthorisation, ["oldIdentity"] = Encoding.UTF8.GetString(DurableFile.ReadShared(IdentityPath)) });
        }

        Directory.CreateDirectory(Path.GetDirectoryName(ledgerPath)!);
        Write(IdentityPath, new()
        {
            ["ledgerId"] = identity.LedgerId, ["ledgerPath"] = identity.LedgerPath, ["createdAt"] = Times.Text(identity.CreatedAt), ["predecessorLedgerId"] = identity.PredecessorLedgerId,
            ["predecessorSha256"] = identity.PredecessorSha256, ["predecessorTipSequence"] = identity.PredecessorTipSequence, ["predecessorState"] = identity.PredecessorState, ["evidential"] = false,
        });
        FinishSetUp(identity);
        return identity;
    }

    /// <summary>
    /// The last steps of setting up a ledger. Each is done only if it is still missing, so a successor whose start was interrupted can be finished. Only for a ledger that nobody
    /// has written to yet: a new one, or a successor that is still under quarantine.
    /// </summary>
    private void FinishSetUp(LedgerIdentity identity)
    {
        if (File.Exists(TipPath) && ReadableTip()?.LedgerId != identity.LedgerId)
        {
            File.Move(TipPath, Path.Combine(_folder, $"ledger-known-tip.{identity.PredecessorLedgerId}.{Guid.NewGuid():N}.json"), overwrite: false);
        }

        if (!File.Exists(TipPath))
        {
            SaveTip(new KnownTip(identity.LedgerId, -1, Hashing.Genesis, 0)); // "set up and still empty". From now on this file must always exist
        }

        if (!File.Exists(identity.LedgerPath))
        {
            using var created = new FileStream(identity.LedgerPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        }
    }

    /// <summary>True when this successor was already started for the quarantined ledger but the start did not finish. The missing steps are done now.</summary>
    public bool ResumeSuccessor(string ledgerId, string ledgerPath, string quarantinedLedgerId)
    {
        if (Identity() is not { } identity || identity.LedgerId != ledgerId || identity.PredecessorLedgerId != quarantinedLedgerId || !DurableFile.SamePath(identity.LedgerPath, ledgerPath))
        {
            return false;
        }

        using var gate = DurableFile.TakeGate(GatePath, TimeSpan.FromSeconds(10)) ?? throw new CustodyException("The ledger is in use.");
        FinishSetUp(identity);
        return true;
    }

    /// <summary>The known tip, or null when there is none or it cannot be read. For steps that replace it anyway.</summary>
    private KnownTip? ReadableTip()
    {
        try
        {
            return Tip();
        }
        catch (CustodyException)
        {
            return null;
        }
    }

    /// <summary>
    /// Stops writing by hand. Stopping needs no permission; only going on does. It is the way forward when the writer already refuses but placed no quarantine itself, for example
    /// because of a verifier report or a custody file that cannot be read. A quarantine file or a record of the reports that cannot be read is kept under another name.
    /// </summary>
    public void QuarantineByHand(string reasonCode, DateTimeOffset now)
    {
        using var gate = DurableFile.TakeGate(GatePath, TimeSpan.FromSeconds(10)) ?? throw new CustodyException("The ledger is in use.");
        var identity = Identity() ?? throw new CustodyException("No ledger is set up.");
        try
        {
            _ = Quarantine();
        }
        catch (CustodyException)
        {
            File.Move(QuarantinePath, $"{QuarantinePath}.unreadable-{Guid.NewGuid():N}");
        }

        var snapshot = LedgerSnapshot.Take(identity.LedgerPath);
        var scan = LedgerScan.Read(snapshot.Bytes);
        var sound = snapshot.FailureCode is null && (scan.IsEmpty || scan.IsClean) && ReadableTip() is { } tip && tip.LedgerId == identity.LedgerId && GovernanceAuditLedgerWriter.TipFits(tip, scan);
        PlaceQuarantine(new QuarantineRecord(identity.LedgerId, reasonCode, "PLACED_BY_OPERATOR", now, snapshot.Bytes.LongLength, snapshot.FailureCode is null ? Hashing.Sha256Hex(snapshot.Bytes) : NoFingerprint, !sound));

        try
        {
            _ = ReportState();
        }
        catch (CustodyException)
        {
            // Which reports had stopped the writer is not known any more. The quarantine, which is in place already, is the stop now.
            File.Move(ReportStatePath, $"{ReportStatePath}.unreadable-{Guid.NewGuid():N}");
        }
    }

    private void History(string action, Dictionary<string, object?> body)
    {
        body = new(body) { ["action"] = action };
        DurableFile.AppendLine(HistoryPath, CanonicalJson.Text(body));
    }

    private static void Write(string path, Dictionary<string, object?> body) => DurableFile.Replace(path, Encoding.ASCII.GetBytes(CanonicalJson.Text(body)));

    private static T? Read<T>(string path, Func<Dictionary<string, object?>, T> map) where T : class
    {
        try
        {
            return map(StrictJson.ParseObject(DurableFile.ReadShared(path)));
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StrictFormatException or KeyNotFoundException or InvalidCastException or FormatException)
        {
            throw new CustodyException($"A custody file could not be read ({Path.GetFileName(path)}).");
        }
    }

    private static string Text(Dictionary<string, object?> m, string key) => (string)(m[key] ?? throw new KeyNotFoundException(key));

    private static long? Whole(Dictionary<string, object?> m, string key) => m[key] is System.Numerics.BigInteger b ? (long)b : null;
}
