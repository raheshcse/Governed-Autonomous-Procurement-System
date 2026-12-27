using System.Reflection;
using AuditLedger.Format;

namespace AuditLedger.Verifier;

public enum VerificationProfile
{
    /// <summary>File, records and chain only.</summary>
    Local,

    /// <summary>Local plus checkpoints and earlier reports.</summary>
    Checkpointed,

    /// <summary>Checkpointed plus the register comparison.</summary>
    Full,
}

public sealed record VerificationRequest(string LedgerId, string LedgerPath, VerificationProfile Profile)
{
    public string? CheckpointsPath { get; init; }

    public string? RegisterExportPath { get; init; }

    /// <summary>The ledger this one replaced after an incident, and the fingerprint it had then. Decisions whose records are all there are not expected again.</summary>
    public string? PredecessorPath { get; init; }

    public string? PredecessorSha256 { get; init; }

    /// <summary>With authenticity on, signatures are judged against the key registry. Off = AUTH_NOT_ASSESSED, never "authentic".</summary>
    public bool Authenticity { get; init; }

    public string? AttestationsPath { get; init; }

    public string? AttestationCheckpointsPath { get; init; }

    public string? RegistryPath { get; init; }

    /// <summary>The root key id, given by configuration and not read from the registry.</summary>
    public string? PinnedRootKeyId { get; init; }

    public TimeSpan MaxRegistryAge { get; init; } = TimeSpan.FromDays(90);

    /// <summary>The folder of earlier reports. The new report is added there.</summary>
    public string? ReportsFolder { get; init; }

    /// <summary>The longest <see cref="WriteGrace"/> that is used, whatever was asked for. A long grace would let unknown records pass as "still being written".</summary>
    public static readonly TimeSpan MaxWriteGrace = TimeSpan.FromMinutes(2);

    /// <summary>A decision younger than this may still be on its way into the ledger. Never more than <see cref="MaxWriteGrace"/>.</summary>
    public TimeSpan WriteGrace { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan ClockTolerance { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long to wait before reading again when only the last line is unfinished (a write may be in progress).</summary>
    public TimeSpan RereadDelay { get; init; } = TimeSpan.FromSeconds(3);

    /// <summary>
    /// An export cannot show a decision that was registered after it was made. So a decision lost in that time is invisible, and the export must be made directly before the run.
    /// </summary>
    public TimeSpan MaxExportAge { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan BlindWindowTarget { get; init; } = TimeSpan.FromMinutes(5);

    public LedgerScanLimits Limits { get; init; } = new();
}

/// <summary>The result of one run. It holds codes, positions, counts and hashes, never payload values.</summary>
public sealed record VerificationReport(
    string LedgerId, VerificationProfile Profile, DateTimeOffset StartedAt, DateTimeOffset EndedAt, VerificationStatus Overall, AuthenticityStatus Authenticity,
    LedgerFileState LedgerState, long SizeBytes, string LedgerSha256, long TipSequence, string? TipHash, long HighestCheckpoint, int CheckpointCount, string? LastCheckpointReference, int RegistryVersion,
    int DecisionsChecked, int DecisionsInFlight, long UnwitnessedEntries, bool BlocksAppend, IReadOnlyList<string> Qualifiers, IReadOnlyDictionary<string, string> Coverage, IReadOnlyList<Finding> Findings)
{
    public const string Statement =
        "This report states what was checked and found. It is not a permission to write, not a statement about who wrote the records, and not an approval of any purchase or decision. "
        + "Properties marked NOT_CHECKED or UNAVAILABLE are not established.";

    /// <summary>The verifier runs as software on the same computer as the system it checks unless it is deployed elsewhere, so it does not claim to be independent of that computer's users.</summary>
    public const string Independence = "SOFTWARE_SEPARATION_ONLY";

    public Dictionary<string, object?> ToBody(int number, string? previousReportSha256) => new(StringComparer.Ordinal)
    {
        ["reportVersion"] = 1L,
        ["reportNumber"] = (long)number,
        ["previousReportSha256"] = previousReportSha256,
        ["verifier"] = "AuditLedger.Verifier",
        ["verifierBuild"] = typeof(LedgerScan).Assembly.ManifestModule.ModuleVersionId.ToString(),
        ["independence"] = Independence,
        ["ledgerId"] = LedgerId,
        ["profile"] = Profile.ToString().ToUpperInvariant(),
        ["startedAt"] = Times.Text(StartedAt),
        ["endedAt"] = Times.Text(EndedAt),
        ["overallStatus"] = Overall.Wire(),
        ["authenticityStatus"] = Authenticity.Wire(),
        ["blocksAppend"] = BlocksAppend,
        ["ledgerState"] = LedgerState.ToString(),
        ["sizeBytes"] = SizeBytes,
        ["ledgerSha256"] = LedgerSha256,
        ["tipSequence"] = TipSequence,
        ["tipHash"] = TipHash,
        ["highestCheckpointSequence"] = HighestCheckpoint,
        ["checkpointCount"] = (long)CheckpointCount,
        ["lastCheckpointReference"] = LastCheckpointReference,
        ["registryVersion"] = (long)RegistryVersion,
        ["decisionsChecked"] = (long)DecisionsChecked,
        ["decisionsInFlight"] = (long)DecisionsInFlight,
        ["unwitnessedEntries"] = UnwitnessedEntries,
        ["qualifiers"] = Qualifiers.Select(object? (q) => q).ToList(),
        ["coverage"] = Coverage.ToDictionary(c => c.Key, object? (c) => c.Value, StringComparer.Ordinal),
        ["findingCount"] = (long)Findings.Count,
        ["findings"] = Findings.Select(object? (f) => new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["code"] = f.Code, ["property"] = f.Property, ["severity"] = f.Severity.ToString().ToUpperInvariant(), ["line"] = f.Line is { } l ? (long)l : null, ["sequence"] = f.Sequence,
            ["reference"] = f.Reference, ["expected"] = f.Expected, ["found"] = f.Found, ["conditional"] = f.Conditional,
        }).ToList(),
        ["statement"] = Statement,
    };
}

/// <summary>
/// One read-only verification (Phase 7.3.3 sections 5 to 10). It opens the ledger, checkpoints, attestations, registry and register export for reading only. It repairs
/// nothing, uses no result from the writer or the SDK, and any input it cannot read lowers the result instead of being skipped.
/// </summary>
public sealed class VerificationRun(VerificationRequest request, TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly List<Finding> _findings = [];
    private readonly List<string> _qualifiers = [];
    private readonly Dictionary<string, string> _coverage = new(StringComparer.Ordinal);

    private TimeSpan Grace => request.WriteGrace < TimeSpan.Zero ? TimeSpan.Zero : request.WriteGrace > VerificationRequest.MaxWriteGrace ? VerificationRequest.MaxWriteGrace : request.WriteGrace;

    private void Error(string code, string property, long? sequence = null, string? reference = null, string? expected = null, string? found = null) =>
        _findings.Add(new Finding(code, property, FindingSeverity.Error, null, sequence, reference, expected, found));

    private void Note(string code, string property, FindingSeverity severity = FindingSeverity.Note, long? sequence = null, string? reference = null) =>
        _findings.Add(new Finding(code, property, severity, null, sequence, reference));

    /// <summary>Always gives a report. An unforeseen failure is itself a finding (UNAVAILABLE), so an older, better report never stays the newest one.</summary>
    public VerificationReport Execute()
    {
        var started = _time.GetUtcNow();
        try
        {
            return Run(started);
        }
        catch (Exception)
        {
            Error("VER_RUN_FAILED", Property.File);
            var coverage = _coverage.Keys.ToDictionary(k => k, _ => "UNAVAILABLE", StringComparer.Ordinal);
            return new VerificationReport(request.LedgerId, request.Profile, started, _time.GetUtcNow(), Codes.Overall(_findings), request.Authenticity ? AuthenticityStatus.Unavailable : AuthenticityStatus.NotAssessed,
                LedgerFileState.Unreadable, 0, Hashing.Sha256Hex([]), -1, null, -1, 0, null, 0, 0, 0, 0, Blocks(Codes.Overall(_findings)), ["RUN_FAILED"], coverage, _findings);
        }
    }

    private VerificationReport Run(DateTimeOffset started)
    {
        foreach (var p in new[] { Property.File, Property.Record, Property.Chain, Property.Checkpoint, Property.Register, Property.Authenticity })
        {
            _coverage[p] = "NOT_CHECKED";
        }

        // The register export is read BEFORE the ledger, so a decision written in between can only make the ledger look fuller, never emptier.
        var register = request.Profile == VerificationProfile.Full ? ReadRegister() : null;
        _ledgerReadFrom = _time.GetUtcNow(); // before the reading starts: checking a large ledger can take longer than the grace, and that is no fault of the decisions
        var (snapshot, scan) = ReadLedger();
        var readable = snapshot.FailureCode is null;
        if (!readable)
        {
            Error(snapshot.FailureCode!, Property.File);
            _coverage[Property.File] = "UNAVAILABLE";
        }
        else
        {
            _coverage[Property.File] = _coverage[Property.Record] = _coverage[Property.Chain] = "CHECKED";
            _findings.AddRange(scan.Findings);
            foreach (var future in scan.Records.Where(r => Times.FromLedger(r.Timestamp) > _time.GetUtcNow() + request.ClockTolerance))
            {
                Error(Codes.TimestampInFuture, Property.Chain, future.Sequence); // otherwise a forged record could stay "just written" for ever
            }
        }

        ReadPredecessor(register, scan);
        var history = ReadHistory();
        var registry = request.Authenticity ? ReadRegistry(history) : null;
        var checkpoints = new CheckpointResult(-1, 0, null, null);
        if (request.Profile != VerificationProfile.Local)
        {
            checkpoints = CheckCheckpoints(scan, readable, registry, history, register);
        }

        if (request.ReportsFolder is not null && history is null)
        {
            _qualifiers.Add("NO_EARLIER_REPORT"); // a first run, or somebody removed all earlier reports: the two look the same
        }

        if (_latestWasMissing)
        {
            _qualifiers.Add("LATEST_REPORT_COPY_MISSING"); // the newest report may have been removed together with its copy
        }

        if (readable && history is not null)
        {
            CheckPrefix(scan, history);
        }

        if (register is not null && readable)
        {
            CheckRegister(scan, register);
        }

        if (request.Authenticity && readable)
        {
            CheckAttestations(scan, registry, register);
        }

        if (readable && scan.IsEmpty)
        {
            // RPT-09b: an empty ledger is never plainly VALID.
            var expected = request.Profile == VerificationProfile.Full && register is { Decisions.Count: 0 } && checkpoints.Count == 0 && history is null or { TipSequence: < 0 } && _coverage[Property.Checkpoint] == "CHECKED";
            if (expected)
            {
                _qualifiers.Add("EMPTY_EXPECTED_INITIALISED");
            }
            else
            {
                Error(Codes.EmptyUnconfirmed, Property.File);
            }
        }

        if (_inFlight > 0)
        {
            _qualifiers.Add("DECISIONS_IN_FLIGHT"); // these were NOT checked
            _qualifiers.Add($"WRITE_GRACE_SECONDS_{(long)Grace.TotalSeconds}");
        }

        _qualifiers.Add(request.Profile switch { VerificationProfile.Local => "SCOPE_LOCAL_ONLY", VerificationProfile.Checkpointed => "SCOPE_NO_REGISTER", _ => "SCOPE_FULL" });
        if (!request.Authenticity)
        {
            _qualifiers.Add("SCOPE_NO_AUTHENTICITY");
        }

        var unwitnessed = readable ? Math.Max(0, (scan.Tip?.Sequence ?? -1) - checkpoints.Highest) : 0;
        if (request.Profile != VerificationProfile.Local && unwitnessed > 0)
        {
            _qualifiers.Add("UNWITNESSED_TAIL");
        }

        var overall = Codes.Overall(_findings);
        return new VerificationReport(request.LedgerId, request.Profile, started, _time.GetUtcNow(), overall, JudgeAuthenticity(registry), snapshot.State, snapshot.Bytes.LongLength, scan.Sha256,
            scan.Tip?.Sequence ?? -1, scan.Tip?.EntryHash, Math.Max(checkpoints.Highest, -1), checkpoints.Count, checkpoints.LastReference, Math.Max(registry?.Version ?? 0, history?.RegistryVersion ?? 0), _checked, _inFlight, unwitnessed,
            Blocks(overall), _qualifiers, _coverage, _findings);
    }

    /// <summary>
    /// Which results stop new appends (7.3.3 section 12.2): broken or contradicted evidence, and records nobody can explain. Records that are only MISSING do not block, because
    /// writing them late is the cure. An outage does not block either: the writer makes its own full check each time.
    /// </summary>
    private bool Blocks(VerificationStatus overall) =>
        overall is VerificationStatus.Invalid or VerificationStatus.CheckpointMismatch
        || _findings.Any(f => f.Severity == FindingSeverity.Error && f.Code is "REC_UNREGISTERED_ENTRY" or "REC_UNEXPECTED_ENTRY" or "REC_DUPLICATE_ROLE" or "REC_DUPLICATE_REGISTER_ID" or "REC_OUTCOME_INCONSISTENT" or "REC_FIELD_DISAGREEMENT" or "REC_PAYLOAD_CONTRACT_VIOLATION");

    // ---------- ledger ----------

    private (LedgerSnapshot, LedgerScan) ReadLedger()
    {
        var snapshot = LedgerSnapshot.Take(request.LedgerPath, request.Limits);
        var scan = LedgerScan.Read(snapshot.Bytes, request.Limits);
        for (var i = 0; i < 3 && OnlyLastLineUnfinished(scan); i++)
        {
            // An unfinished last line can be a write in progress. Look again; only a line that stays unfinished is damage.
            Thread.Sleep(request.RereadDelay);
            var again = LedgerSnapshot.Take(request.LedgerPath, request.Limits);
            if (again.Bytes.AsSpan().SequenceEqual(snapshot.Bytes))
            {
                return (again, scan);
            }

            snapshot = again;
            scan = LedgerScan.Read(again.Bytes, request.Limits);
        }

        return OnlyLastLineUnfinished(scan) ? (new LedgerSnapshot(LedgerFileState.Unreadable, snapshot.Bytes, Codes.Unstable), scan) : (snapshot, scan);
    }

    private static bool OnlyLastLineUnfinished(LedgerScan scan)
    {
        var errors = scan.Findings.Where(f => f.Severity == FindingSeverity.Error).ToList();
        return errors.Count > 0 && errors.Any(f => f.Code == Codes.FinalNewlineMissing) && errors.All(f => f.Code == Codes.FinalNewlineMissing || (f.Code == Codes.LineTruncated && f.Line == scan.LineCount));
    }

    /// <summary>The record with this sequence number. In a sound ledger it is at that position; otherwise the first one that claims the number.</summary>
    private static LedgerRecord? At(LedgerScan scan, long sequence) =>
        sequence >= 0 && sequence < scan.Records.Count && scan.Records[(int)sequence].Sequence == sequence ? scan.Records[(int)sequence] : scan.Records.FirstOrDefault(r => r.Sequence == sequence);

    // ---------- earlier reports ----------

    private bool _latestWasMissing;

    private ReportHistory? ReadHistory()
    {
        if (request.ReportsFolder is null)
        {
            return null;
        }

        try
        {
            _latestWasMissing = ReportChain.LatestIsMissing(request.ReportsFolder);
            return ReportStore.ReadHistory(request.ReportsFolder, request.LedgerId);
        }
        catch (Exception ex) when (ex is StrictFormatException or IOException or UnauthorizedAccessException)
        {
            Error("VER_REPORT_HISTORY_UNAVAILABLE", Property.Report);
            return null;
        }
    }

    private void CheckPrefix(LedgerScan scan, ReportHistory history)
    {
        if (history.TipSequence < 0)
        {
            return;
        }

        var entry = At(scan, history.TipSequence);
        if (entry is null || entry.EntryHash != history.TipHash)
        {
            Error(Codes.PrefixChanged, Property.Chain, history.TipSequence, null, history.TipHash, entry?.EntryHash);
        }
    }

    // ---------- registry ----------

    private KeyRegistry? ReadRegistry(ReportHistory? history)
    {
        if (request.RegistryPath is null || request.PinnedRootKeyId is null)
        {
            Error("KEY_STORE_UNAVAILABLE", Property.Authenticity);
            return null;
        }

        try
        {
            var registry = KeyRegistry.Load(request.RegistryPath, request.PinnedRootKeyId);
            if (history is not null && registry.Version < history.RegistryVersion)
            {
                Error("KEY_REGISTRY_ROLLBACK", Property.Authenticity, registry.Version); // an earlier report saw a newer list: revocations may be hidden
                return null;
            }

            if (_time.GetUtcNow() - registry.IssuedAt > request.MaxRegistryAge)
            {
                Error("KEY_TRUST_STALE", Property.Authenticity);
                return null;
            }

            return registry;
        }
        catch (StrictFormatException)
        {
            Error("KEY_UNTRUSTED", Property.Authenticity);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error("KEY_STORE_UNAVAILABLE", Property.Authenticity);
        }

        return null;
    }

    private static readonly HashSet<string> Good = new(StringComparer.Ordinal) { "SIG_VALID_LIMITED" };

    // ---------- checkpoints ----------

    private sealed record CheckpointResult(long Highest, int Count, string? LastReference, DateTimeOffset? LastRecordedAt);

    private CheckpointResult CheckCheckpoints(LedgerScan scan, bool ledgerReadable, KeyRegistry? registry, ReportHistory? history, RegisterExport? register)
    {
        IReadOnlyList<EvidenceEnvelope> stored;
        try
        {
            stored = request.CheckpointsPath is { } path ? EvidenceStore.ReadAll(path) : throw new FileNotFoundException();
        }
        catch (StrictFormatException)
        {
            Error("CKPT_STORE_DAMAGED", Property.Checkpoint);
            _coverage[Property.Checkpoint] = "CHECKED";
            return new(-1, 0, null, null);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error("CKPT_STORE_UNAVAILABLE", Property.Checkpoint);
            _coverage[Property.Checkpoint] = "UNAVAILABLE";
            return new(-1, 0, null, null);
        }

        _coverage[Property.Checkpoint] = "CHECKED";
        var references = new HashSet<string>(StringComparer.Ordinal);
        string? previous = null;
        LedgerCheckpointRecord? before = null;
        long highest = -1;
        foreach (var envelope in stored)
        {
            var reference = envelope.Digest();
            LedgerCheckpointRecord c;
            try
            {
                c = LedgerCheckpointRecord.From(envelope);
            }
            catch (StrictFormatException)
            {
                Error("CKPT_RECORD_INVALID", Property.Checkpoint, null, reference);
                previous = reference;
                references.Add(reference);
                continue;
            }

            if (c.PreviousCheckpointReference != previous)
            {
                Error("CKPT_REFERENCE_BROKEN", Property.Checkpoint, c.Sequence, reference, previous, c.PreviousCheckpointReference);
            }

            if (c.LedgerId != request.LedgerId)
            {
                Error("CKPT_LEDGER_ID_MISMATCH", Property.Checkpoint, c.Sequence, reference);
            }

            if (before is not null && (c.Sequence < before.Sequence || (c.Sequence == before.Sequence && c.EntryHash != before.EntryHash)))
            {
                Error(c.Sequence < before.Sequence ? "CKPT_SEQUENCE_REGRESSION" : "CKPT_FORK", Property.Checkpoint, c.Sequence, reference);
            }

            if (!Hashing.IsHash(c.EntryHash))
            {
                Error("CKPT_HASH_FORMAT", Property.Checkpoint, c.Sequence, reference);
            }
            else if (ledgerReadable)
            {
                var entry = At(scan, c.Sequence);
                if (c.Sequence > (scan.Tip?.Sequence ?? -1))
                {
                    Error("CKPT_SEQUENCE_BEYOND_TIP", Property.Checkpoint, c.Sequence, reference);
                }
                else if (entry is null || entry.EntryHash != c.EntryHash || entry.ComputedHash != c.EntryHash)
                {
                    Error("CKPT_HASH_MISMATCH", Property.Checkpoint, c.Sequence, reference, c.EntryHash, entry?.ComputedHash);
                }
                else
                {
                    if (c.LastGovernanceDecisionId is { } decision && scan.Records.LastOrDefault(r => r.Sequence <= c.Sequence && AuditContract.RoleOf(r.Payload) is AuditContract.Summary or AuditContract.EvaluationError)?.DecisionId != decision)
                    {
                        Error("CKPT_DECISION_MISMATCH", Property.Checkpoint, c.Sequence, reference);
                    }

                    if (c.CheckpointTimestamp < Times.FromLedger(entry.Timestamp) - request.ClockTolerance)
                    {
                        Error("CKPT_TIMESTAMP_ANOMALY", Property.Checkpoint, c.Sequence, reference);
                    }
                }
            }

            if (c.CheckpointRecordedAt < c.CheckpointTimestamp - request.ClockTolerance || c.CheckpointRecordedAt < before?.CheckpointRecordedAt - request.ClockTolerance || c.CheckpointRecordedAt > _time.GetUtcNow() + request.ClockTolerance)
            {
                Error("CKPT_TIMESTAMP_ANOMALY", Property.Checkpoint, c.Sequence, reference);
            }

            if (registry is not null)
            {
                Authentic(registry, envelope, EvidenceContext.Checkpoint, c.CheckpointRecordedAt, c.WriterIdentity, c.Sequence, reference);
            }
            else if (!request.Authenticity && envelope.Signature is null)
            {
                Note("CKPT_UNSIGNED", Property.Checkpoint, FindingSeverity.Note, c.Sequence, reference);
            }

            highest = Math.Max(highest, c.Sequence);
            before = c;
            previous = reference;
            references.Add(reference);
        }

        if (stored.Count == 0 && ledgerReadable && !scan.IsEmpty)
        {
            Error("CKPT_NONE_SUPPLIED", Property.Checkpoint); // without a checkpoint nobody can exclude that entries were cut off the end
        }

        // Rollback of the store itself: an earlier report or the register knew a checkpoint that is gone.
        if (history is not null && (highest < history.HighestCheckpoint || stored.Count < history.CheckpointCount || (history.LastCheckpointReference is { } last && !references.Contains(last))))
        {
            Error("CKPT_ROLLBACK_SUSPECTED", Property.Checkpoint, history.HighestCheckpoint, history.LastCheckpointReference);
        }

        foreach (var d in register?.Decisions.Where(d => d.ConfirmedCheckpointReference is { } r && !references.Contains(r) && !_inPredecessor.Contains(d.GovernanceDecisionId)) ?? [])
        {
            Error("CKPT_REMOVED_SUSPECTED", Property.Checkpoint, null, d.GovernanceDecisionId);
        }

        if (before is not null && (scan.Tip?.Sequence ?? -1) > highest && _time.GetUtcNow() - before.CheckpointRecordedAt > request.BlindWindowTarget)
        {
            Note("CKPT_BLIND_WINDOW_EXCEEDED", Property.Checkpoint, FindingSeverity.Alert, highest);
        }

        return new(highest, stored.Count, previous, before?.CheckpointRecordedAt);
    }

    // ---------- signatures ----------

    private bool Authentic(KeyRegistry registry, EvidenceEnvelope envelope, string context, DateTimeOffset? claimedTime, string claimedIdentity, long? sequence, string reference)
    {
        var code = registry.Judge(envelope, context, request.LedgerId, claimedTime, _time.GetUtcNow());
        if (code == "SIG_VALID_LIMITED" && registry.Find(envelope.KeyId)!.IdentityLabel != claimedIdentity)
        {
            code = "SIG_SIGNER_NOT_AUTHORISED";
        }

        if (Good.Contains(code))
        {
            return true;
        }

        Error(code, Property.Authenticity, sequence, reference);
        return false;
    }

    private void CheckAttestations(LedgerScan scan, KeyRegistry? registry, RegisterExport? register)
    {
        if (registry is null)
        {
            _coverage[Property.Authenticity] = "UNAVAILABLE";
            return;
        }

        IReadOnlyList<EvidenceEnvelope> attestations, anchors;
        try
        {
            attestations = request.AttestationsPath is { } a ? EvidenceStore.ReadAll(a) : throw new FileNotFoundException();
            anchors = request.AttestationCheckpointsPath is { } b ? EvidenceStore.ReadAll(b) : []; // configured but missing is an outage, not "no anchors"
        }
        catch (StrictFormatException)
        {
            Error("SIG_METADATA_INVALID", Property.Authenticity);
            _coverage[Property.Authenticity] = "CHECKED";
            return;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Error("ATT_STORE_UNAVAILABLE", Property.Authenticity);
            _coverage[Property.Authenticity] = "UNAVAILABLE";
            return;
        }

        _coverage[Property.Authenticity] = "CHECKED";
        if (request.AttestationCheckpointsPath is not null && anchors.Count == 0 && attestations.Count > 0)
        {
            Error("ATT_ANCHORS_EMPTY", Property.Authenticity); // the file is there but holds no time evidence: never made, or emptied
        }

        var digests = attestations.Select(x => x.Digest()).ToList();
        var anchored = ReadAnchors(registry, anchors, digests);
        var bySequence = new Dictionary<long, string>();
        var attested = new HashSet<long>();
        string? previous = null;
        for (var i = 0; i < attestations.Count; i++)
        {
            AttestationRecord a;
            try
            {
                a = AttestationRecord.From(attestations[i]);
            }
            catch (StrictFormatException)
            {
                Error("SIG_METADATA_INVALID", Property.Authenticity, null, digests[i]);
                previous = digests[i];
                continue;
            }

            if (a.PreviousAttestationDigest != previous)
            {
                Error("ATT_REFERENCE_BROKEN", Property.Authenticity, null, digests[i]);
            }

            previous = digests[i];
            var good = Authentic(registry, attestations[i], EvidenceContext.Attestation, anchored[i], a.AttestedIdentity, null, a.GovernanceDecisionId);
            foreach (var (sequence, hash) in a.Entries)
            {
                if (bySequence.TryGetValue(sequence, out var other) && other != hash)
                {
                    Error("ATT_CONFLICT", Property.Authenticity, sequence, a.GovernanceDecisionId);
                    good = false;
                }

                bySequence[sequence] = hash;
                var entry = At(scan, sequence);
                if (entry is null || entry.ComputedHash != hash || entry.EntryHash != hash || entry.DecisionId != a.GovernanceDecisionId || entry.IdentityKey != a.AttestedIdentity)
                {
                    Error("ATT_LEDGER_MISMATCH", Property.Authenticity, sequence, a.GovernanceDecisionId, hash, entry?.ComputedHash);
                    good = false;
                }
            }

            if (good)
            {
                attested.UnionWith(a.Entries.Select(x => x.Sequence));
            }
        }

        var cutoff = (register?.ExportedAt ?? _time.GetUtcNow()) - Grace;
        foreach (var missing in scan.Records.Where(r => !bySequence.ContainsKey(r.Sequence) && Times.FromLedger(r.Timestamp) < cutoff).GroupBy(r => r.DecisionId))
        {
            Error("ATT_MISSING", Property.Authenticity, missing.First().Sequence, missing.Key); // unsigned evidence is reported as unsigned, not as forged
        }

        if (attested.Count > 0)
        {
            Note(anchored.Any(x => x is null) ? "ANCHOR_NONE" : "ANCHOR_CUSTODIAN_TIME_ONLY", Property.Authenticity);
        }
    }

    /// <summary>For each attestation: the earliest time a valid attestation-store checkpoint covered it. That is a time the custodian wrote, not independent proof.</summary>
    private DateTimeOffset?[] ReadAnchors(KeyRegistry registry, IReadOnlyList<EvidenceEnvelope> anchors, List<string> digests)
    {
        var result = new DateTimeOffset?[digests.Count];
        string? previous = null;
        long lastCount = 0;
        foreach (var envelope in anchors)
        {
            var reference = envelope.Digest();
            try
            {
                var c = AttestationCheckpointRecord.From(envelope);
                if (c.PreviousReference != previous || c.Count < lastCount)
                {
                    Error("ATT_ANCHOR_CHAIN_BROKEN", Property.Authenticity, null, reference);
                }
                else if (c.Count > digests.Count || c.Count < 1 || digests[(int)c.Count - 1] != c.HeadDigest)
                {
                    Error("ATT_ROLLBACK_SUSPECTED", Property.Authenticity, null, reference); // attestations that once existed are gone or changed
                }
                else if (Authentic(registry, envelope, EvidenceContext.AttestationCheckpoint, c.RecordedAt, c.CustodianIdentity, null, reference))
                {
                    for (var i = 0; i < c.Count; i++)
                    {
                        result[i] ??= c.RecordedAt;
                    }
                }

                lastCount = Math.Max(lastCount, c.Count);
            }
            catch (StrictFormatException)
            {
                Error("SIG_METADATA_INVALID", Property.Authenticity, null, reference);
            }

            previous = reference;
        }

        return result;
    }

    private AuthenticityStatus JudgeAuthenticity(KeyRegistry? registry)
    {
        if (!request.Authenticity)
        {
            return AuthenticityStatus.NotAssessed;
        }

        var errors = _findings.Where(f => f.Property == Property.Authenticity && f.Severity == FindingSeverity.Error).ToList();
        if (errors.Any(f => Codes.StatusOf(f) == VerificationStatus.CheckpointMismatch))
        {
            return AuthenticityStatus.Failed;
        }

        if (errors.Any(f => Codes.StatusOf(f) == VerificationStatus.Unavailable) || _coverage[Property.Authenticity] == "UNAVAILABLE" && registry is not null)
        {
            return AuthenticityStatus.Unavailable;
        }

        // Verified would need a trusted time stamp from outside. Without one, the best honest answer is "partial".
        return registry is null || errors.Any(f => Codes.StatusOf(f) == VerificationStatus.Unverifiable) || !_findings.Any(f => f.Code.StartsWith("ANCHOR_", StringComparison.Ordinal))
            ? AuthenticityStatus.Unverifiable
            : AuthenticityStatus.Partial;
    }

    // ---------- register ----------

    private DateTimeOffset _ledgerReadFrom;
    private DateTimeOffset _exportedAt;
    private int _checked;
    private int _inFlight;

    private RegisterExport? ReadRegister()
    {
        try
        {
            var export = request.RegisterExportPath is { } path ? RegisterExport.Parse(DurableFile.ReadShared(path)) : throw new FileNotFoundException();
            _coverage[Property.Register] = "CHECKED";
            _exportedAt = export.ExportedAt;
            _qualifiers.Add($"REGISTER_EXPORT_AGE_SECONDS_{(long)Math.Max(0, (_time.GetUtcNow() - export.ExportedAt).TotalSeconds)}"); // decisions registered later than this are not covered
            if (_time.GetUtcNow() - export.ExportedAt > request.MaxExportAge || export.ExportedAt > _time.GetUtcNow() + request.ClockTolerance)
            {
                Error("REC_EXPORT_STALE", Property.Register);
            }

            foreach (var d in export.Decisions.Where(d => d.RecordedAt > export.ExportedAt + request.ClockTolerance))
            {
                Error("REC_REGISTER_TIME_IN_FUTURE", Property.Register, null, d.GovernanceDecisionId); // otherwise a lost decision could stay "on its way" for ever
            }

            return export;
        }
        catch (Exception ex) when (ex is StrictFormatException or IOException or UnauthorizedAccessException)
        {
            Error("REC_REGISTER_UNAVAILABLE", Property.Register);
            _coverage[Property.Register] = "UNAVAILABLE";
            return null;
        }
    }

    private readonly HashSet<string> _inPredecessor = new(StringComparer.Ordinal);

    /// <summary>Finds decisions that are complete in the replaced ledger. Its own faults are the old ledger's story; here only records whose own hash is right count.</summary>
    private void ReadPredecessor(RegisterExport? register, LedgerScan current)
    {
        if (request.PredecessorPath is null || register is null)
        {
            return;
        }

        var snapshot = LedgerSnapshot.Take(request.PredecessorPath, request.Limits);
        if (snapshot.FailureCode is not null || Hashing.Sha256Hex(snapshot.Bytes) != request.PredecessorSha256)
        {
            Error("REC_PREDECESSOR_UNAVAILABLE", Property.Register);
            return;
        }

        var old = LedgerScan.Read(snapshot.Bytes, request.Limits).Records;
        var present = current.Records.Select(r => r.EntryHash).ToHashSet(StringComparer.Ordinal);
        if (old.Count > 0 && (old[0].Sequence != 0 || old[0].PrevHash != Hashing.Genesis || old.Any(r => present.Contains(r.EntryHash))))
        {
            Error("REC_PREDECESSOR_INCONSISTENT", Property.Register, 0); // it shares records with this ledger or has no beginning, so it is a copy or a piece of it and not an older one. It may not explain what is missing here
            return;
        }

        var records = old.Where(r => r.HashOk && r.DecisionId is not null).ToLookup(r => r.DecisionId!, StringComparer.Ordinal);
        foreach (var d in register.Decisions.Where(d => AuditContract.ExpectedRoles(d.EvaluationError).All(role => records[d.GovernanceDecisionId].Any(r => AuditContract.RoleOf(r.Payload) == role))).ToList())
        {
            _inPredecessor.Add(d.GovernanceDecisionId);
            var before = _findings.Count;
            CheckDecision(d, records[d.GovernanceDecisionId].ToList(), DateTimeOffset.MinValue);
            if (_findings.Count > before)
            {
                // The old records contradict the register. Reported once per decision; it does not stop the new ledger, which is not at fault.
                _findings.RemoveRange(before, _findings.Count - before);
                Error("REC_PREDECESSOR_INCONSISTENT", Property.Register, null, d.GovernanceDecisionId);
            }
        }

        var registered = register.Decisions.Select(d => d.GovernanceDecisionId).ToHashSet(StringComparer.Ordinal);
        foreach (var unknown in records.Where(g => !registered.Contains(g.Key)))
        {
            Error("REC_PREDECESSOR_INCONSISTENT", Property.Register, null, unknown.Key); // the old ledger holds a decision that nobody registered
        }

        if (_inPredecessor.Count > 0)
        {
            Note("REC_IN_PREDECESSOR_LEDGER", Property.Register);
            _qualifiers.Add("DECISIONS_IN_PREDECESSOR");
            _qualifiers.Add("PREDECESSOR_SHA256_" + request.PredecessorSha256); // compare it with the custody record: this program only knows what it was given
        }
    }

    private void CheckRegister(LedgerScan scan, RegisterExport register)
    {
        foreach (var twice in register.Decisions.GroupBy(d => d.GovernanceDecisionId).Where(g => g.Count() > 1))
        {
            Error("REC_DUPLICATE_REGISTER_ID", Property.Register, null, twice.Key);
        }

        var cutoff = register.ExportedAt - Grace;
        var recent = _ledgerReadFrom - Grace;
        var known = register.Decisions.GroupBy(d => d.GovernanceDecisionId).ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        foreach (var entry in scan.Records.Where(r => r.DecisionId is null || AuditContract.RoleOf(r.Payload) is null || r.Text("governanceDecisionId") != r.DecisionId))
        {
            Error("REC_UNEXPECTED_ENTRY", Property.Register, entry.Sequence);
        }

        var groups = scan.Records.Where(r => r.DecisionId is not null).GroupBy(r => r.DecisionId!).ToDictionary(g => g.Key, g => g.ToList(), StringComparer.Ordinal);
        foreach (var (id, entries) in groups.Where(g => !known.ContainsKey(g.Key)))
        {
            // Written before the export was made: nobody registered it. Written just now: it is still on its way, and the next export will show it.
            // Written after the export but not just now: this export cannot tell, so the result may not be VALID. A new export decides.
            var written = entries.Select(e => Times.FromLedger(e.Timestamp)).ToList();
            if (written.All(t => t >= cutoff) && written.Any(t => t < recent))
            {
                Error("REC_ENTRY_NOT_IN_EXPORT", Property.Register, entries[0].Sequence, id);
            }
            else if (written.All(t => t >= cutoff && t <= _time.GetUtcNow() + request.ClockTolerance))
            {
                Note("REC_IN_FLIGHT", Property.Register, FindingSeverity.Note, null, id);
                _inFlight++;
            }
            else
            {
                Error("REC_UNREGISTERED_ENTRY", Property.Register, entries[0].Sequence, id);
            }
        }

        foreach (var d in known.Values.Where(d => !_inPredecessor.Contains(d.GovernanceDecisionId) || groups.ContainsKey(d.GovernanceDecisionId)))
        {
            CheckDecision(d, groups.GetValueOrDefault(d.GovernanceDecisionId) ?? [], recent); // the ledger was read just now, so the age of the export is no excuse
        }
    }

    /// <param name="mayBeOnItsWaySince">A decision registered after this moment may still be written.</param>
    private void CheckDecision(ExportedDecision d, List<LedgerRecord> entries, DateTimeOffset mayBeOnItsWaySince)
    {
        var id = d.GovernanceDecisionId;
        var expected = AuditContract.ExpectedRoles(d.EvaluationError);
        var roles = entries.Where(e => AuditContract.RoleOf(e.Payload) is not null).ToLookup(e => AuditContract.RoleOf(e.Payload)!);
        var complete = expected.All(r => roles[r].Any());
        if (!complete && d.RecordedAt >= mayBeOnItsWaySince)
        {
            Note("REC_IN_FLIGHT", Property.Register, FindingSeverity.Note, null, id);
            _inFlight++;
            return;
        }

        _checked++;
        if (!complete)
        {
            var summaryThere = roles[AuditContract.Summary].Any();
            Error(entries.Count == 0 ? "REC_DECISION_NOT_PERSISTED" : summaryThere ? "REC_CONDITION_RECORD_MISSING" : "REC_PARTIAL_PERSISTENCE", Property.Register, null, id);
        }

        if (roles.Any(r => r.Count() > 1))
        {
            Error("REC_DUPLICATE_ROLE", Property.Register, null, id);
        }

        if (roles.Any(r => !expected.Contains(r.Key)) || entries.Any(e => AuditContract.FirstViolation(e.Payload) is not null))
        {
            Error("REC_PAYLOAD_CONTRACT_VIOLATION", Property.Register, null, id);
        }

        if ((d.PersistenceStatus == "Persisted" && !complete) || (d.PersistenceStatus is "NotAttempted" or "NotPersisted" && entries.Any(e => Times.FromLedger(e.Timestamp) < _exportedAt)) // written after the export is no contradiction
           )
        {
            Error("REC_STATUS_DISAGREEMENT", Property.Register, null, id);
        }

        var evaluated = d.EvaluatedAt is { } at ? Times.Text(at) : null;
        if (entries.Any(e => e.Text("runId") != d.RunId || e.Text("sealedProposalHash") != d.SealedProposalHash || e.Text("evaluatedAt") != evaluated))
        {
            Error("REC_FIELD_DISAGREEMENT", Property.Register, null, id);
        }

        if (entries.Any(e => e.Flag("recordedLate") is null || (e.Flag("recordedLate") == true) != (e.Text("delayReasonCode") is not null)))
        {
            Error("REC_LATE_RECORD_INCONSISTENT", Property.Register, null, id);
        }

        foreach (var closing in entries.Where(e => AuditContract.RoleOf(e.Payload) is AuditContract.Summary or AuditContract.EvaluationError))
        {
            if (closing.Flag("recommendationOnly") != true || closing.Flag("procurementApproved") != false || closing.Flag("purchaseOrderCreated") != false)
            {
                Error("REC_OUTCOME_INCONSISTENT", Property.Register, closing.Sequence, id); // this system never approves or orders anything
            }
        }

        var conditions = AuditContract.Conditions.SelectMany((c, i) => roles[c].Take(1).Select(e => (Code: c, Order: i + 1, Entry: e))).ToList();
        if (conditions.Any(c => c.Entry.Whole("conditionOrder") != c.Order))
        {
            Error("REC_CONDITION_ORDER_INVALID", Property.Register, null, id);
        }

        if (roles[AuditContract.Summary].FirstOrDefault() is not { } summary)
        {
            return;
        }

        if (summary.Whole("conditionsRecorded") != AuditContract.Conditions.Count || summary.Whole("conditionsExpected") != AuditContract.Conditions.Count || summary.Whole("conditionCount") != AuditContract.Conditions.Count)
        {
            Error("REC_SUMMARY_COUNT_MISMATCH", Property.Register, summary.Sequence, id);
        }

        if (conditions.Any(c => summary.Text(AuditContract.EntryReferenceKey(c.Code)) != c.Entry.EntryId || c.Entry.Sequence >= summary.Sequence))
        {
            Error("REC_SUMMARY_REF_INVALID", Property.Register, summary.Sequence, id);
        }

        // Records are compared with each other. Governance is never run again and never judged.
        var outcome = summary.Text("governanceOutcome");
        var failed = conditions.Count(c => c.Entry.Flag("passed") != true);
        var consistent = outcome == d.GovernanceOutcome && (conditions.Count != AuditContract.Conditions.Count || (summary.Whole("failedConditionCount") == failed && (outcome == "Allowed") == (failed == 0)))
            && conditions.All(c => (c.Entry.Text("outcome") == "Allowed") == (c.Entry.Flag("passed") == true));
        if (!consistent)
        {
            Error("REC_OUTCOME_INCONSISTENT", Property.Register, summary.Sequence, id);
        }
    }
}
