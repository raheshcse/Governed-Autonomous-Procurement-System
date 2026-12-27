using System.Diagnostics;
using System.Threading.Channels;
using AuditLedger.Format;
using Procurement.Core.Audit;
using SuperSemantics.Vsl;

namespace Procurement.AuditLedgerWriter;

/// <summary>The one call that changes the ledger file. Production uses the VSL SDK so the vendor's format is kept exactly. Tests replace it to break an append on purpose.</summary>
internal interface ILedgerAppender
{
    /// <summary>Appends one record and returns the entry id the ledger gave it.</summary>
    string Append(string ledgerPath, string identityLabel, string decisionId, IReadOnlyDictionary<string, object?> payload);
}

internal sealed class SdkLedgerAppender : ILedgerAppender
{
    public string Append(string ledgerPath, string identityLabel, string decisionId, IReadOnlyDictionary<string, object?> payload) =>
        new VerbaLedger(new JsonlLedgerStore(ledgerPath, fsync: true)).Write(LedgerEntryType.Monitor, identityLabel, decisionId: decisionId, payload: payload).EntryId;
}

/// <summary>
/// The controlled ledger writer (Phase 7.3.3 section 7, PROPOSED; Phase 1B section 7). One background worker owns every write. For each decision it: checks the quarantine,
/// takes its own gate, checks place and identity, checks the WHOLE ledger (see <see cref="VerifiedLedger"/>), checks the register row again, checks for an earlier write, appends the missing records one
/// at a time and checks each one in the file. It never trusts the SDK's answer, never repairs anything, and never sees or returns a governance outcome of its own.
/// </summary>
public sealed class GovernanceAuditLedgerWriter : IAuditLedgerWriter, IAsyncDisposable, IDisposable
{
    /// <summary>No decision = only read the ledger once, so the first real write does not have to.</summary>
    private sealed record Job(RegisteredDecision? Decision, TaskCompletionSource<LedgerWriteResult> Answer);

    /// <summary>A record written longer than this after its decision says so in its own payload.</summary>
    private static readonly TimeSpan LateAfter = TimeSpan.FromMinutes(1);

    private readonly AuditLedgerOptions _options;
    private readonly IGovernanceDecisionRegister _register;
    private readonly LedgerCustody _custody;
    private readonly ILedgerAppender _appender;
    private readonly TimeProvider _time;
    private readonly Channel<Job> _queue;
    private readonly Task _worker;
    private readonly VerifiedLedger _ledger = new(); // used by the one worker only
    private readonly ReportWatch _reports; // the same
    private readonly CancellationTokenSource _stop = new(); // ends a warm-up that is still reading
    private volatile bool _stopping;

    public GovernanceAuditLedgerWriter(AuditLedgerOptions options, IGovernanceDecisionRegister register, TimeProvider? time = null)
        : this(options, register, new SdkLedgerAppender(), time)
    {
    }

    internal GovernanceAuditLedgerWriter(AuditLedgerOptions options, IGovernanceDecisionRegister register, ILedgerAppender appender, TimeProvider? time = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _options = options;
        _register = register;
        _custody = new LedgerCustody(options.CustodyFolder);
        _reports = new ReportWatch(_custody);
        _appender = appender;
        _time = time ?? TimeProvider.System;
        _queue = Channel.CreateBounded<Job>(new BoundedChannelOptions(Math.Max(1, options.QueueLimit)) { SingleReader = true });
        _worker = Task.Factory.StartNew(WorkAsync, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default).Unwrap();
    }

    public Task<LedgerWriteResult> WriteAsync(RegisteredDecision decision)
    {
        ArgumentNullException.ThrowIfNull(decision);
        var job = new Job(decision, new TaskCompletionSource<LedgerWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously));
        return _queue.Writer.TryWrite(job) ? job.Answer.Task : Task.FromResult(Refused(AuditReasonCodes.WriterBusy));
    }

    /// <summary>For tests: how often every record had to be parsed.</summary>
    internal int FullChecks => _ledger.FullChecks;

    /// <summary>
    /// Reads and checks the ledger once in the background. After a restart the first check has to parse every record, which takes longer than one decision may wait when the
    /// ledger is large. This writes nothing, decides nothing and reports nothing: the next write checks again and acts on what it finds.
    /// </summary>
    public void WarmUp() => _queue.Writer.TryWrite(new Job(null, new TaskCompletionSource<LedgerWriteResult>(TaskCreationOptions.RunContinuationsAsynchronously)));

    /// <summary>
    /// Finishes the write that is running and refuses what is still queued (nothing of it was written, so late completion can do it). So stopping waits for one write at most,
    /// and the SDK can hold one write for up to 30 seconds when another program holds its lock.
    /// </summary>
    public async ValueTask DisposeAsync()
    {
        _stopping = true;
        _stop.Cancel();
        _queue.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
    }

    /// <summary>For a host that shuts down synchronously. A finished write is worth waiting for, a stuck one is not.</summary>
    public void Dispose()
    {
        _stopping = true;
        _stop.Cancel();
        _queue.Writer.TryComplete();
        _worker.Wait(TimeSpan.FromSeconds(5));
    }

    private static LedgerWriteResult Refused(string code) => new(LedgerPersistenceStatus.NotPersisted, code, 0);

    private async Task WorkAsync()
    {
        await foreach (var job in _queue.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            LedgerWriteResult result;
            try
            {
                if (job.Decision is null)
                {
                    if (!_stopping && _custody.Identity() is { } identity)
                    {
                        _ = _ledger.Check(identity.LedgerPath, _stop.Token);
                    }

                    continue;
                }

                result = _stopping ? Refused(AuditReasonCodes.WriterBusy) : await AttemptAsync(job.Decision.Record).ConfigureAwait(false);
            }
            catch (Exception)
            {
                // An unforeseen failure says nothing about what is in the file, so nothing is claimed.
                result = new LedgerWriteResult(LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed, 0);
            }

            job.Answer.TrySetResult(result);
        }
    }

    private sealed class Stop(string code) : Exception(code)
    {
        public string Code { get; } = code;
    }

    private async Task<LedgerWriteResult> AttemptAsync(GovernanceDecisionRecord decision)
    {
        var clock = Stopwatch.StartNew();
        try
        {
            CheckNotQuarantined();
            if (!Directory.Exists(Path.GetDirectoryName(_custody.GatePath)))
            {
                return Refused(AuditReasonCodes.LedgerLocationMismatch);
            }

            // Requests never wait for this thread: they only wait for the answer, and only as long as the recorder allows.
            using var gate = TakeGate();
            if (gate is null)
            {
                return Refused(AuditReasonCodes.LockTimeout);
            }

            CheckNotQuarantined(); // again, now that nobody else can be writing
            var identity = CheckPlace();
            var ledger = ReadLedger(identity);
            CheckVerifierReport(identity);
            if (clock.Elapsed >= _options.AttemptLimit)
            {
                return Refused(AuditReasonCodes.VerifyTimeout);
            }

            await CheckRegisterAsync(decision).ConfigureAwait(false);
            return Write(decision, identity, ledger, clock);
        }
        catch (Stop stop)
        {
            return Refused(stop.Code);
        }
        catch (CustodyException)
        {
            return Refused(AuditReasonCodes.LedgerQuarantined); // a custody file that cannot be read stops writing, like a quarantine
        }
    }

    private IDisposable? TakeGate()
    {
        try
        {
            return DurableFile.TakeGate(_custody.GatePath, Min(_options.GateLimit, _options.AttemptLimit));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null; // nothing was written yet, so this is a certain "no"
        }
    }

    private void CheckNotQuarantined()
    {
        if (_custody.Quarantine() is not null)
        {
            throw new Stop(AuditReasonCodes.LedgerQuarantined);
        }
    }

    private LedgerIdentity CheckPlace()
    {
        var identity = _custody.Identity() ?? throw new Stop(AuditReasonCodes.LedgerLocationMismatch);
        var configured = Path.GetFullPath(_options.LedgerPath);
        if (!string.Equals(configured, identity.LedgerPath, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new Stop(AuditReasonCodes.LedgerLocationMismatch);
        }

        return identity;
    }

    /// <summary>Checks 2 to 6: the file exists, is not unexpectedly empty, is completely sound, and still holds the end this writer last saw.</summary>
    private LedgerCheck ReadLedger(LedgerIdentity identity)
    {
        var snapshot = _ledger.Check(identity.LedgerPath);
        var tip = _custody.Tip();
        switch (snapshot.State)
        {
            case LedgerFileState.Absent when tip is null or { Sequence: < 0 }:
                throw new Stop(AuditReasonCodes.LedgerAbsent);
            case LedgerFileState.Absent:
                Quarantine(identity, snapshot, AuditReasonCodes.LedgerAbsent, Codes.FileMissing, damaged: true);
                throw new Stop(AuditReasonCodes.LedgerAbsent);
            case LedgerFileState.Unreadable or LedgerFileState.NotAFile:
                throw new Stop(AuditReasonCodes.LedgerUnreadable); // an outage is not proof of damage: no quarantine
            case LedgerFileState.Empty when tip is { Sequence: >= 0 }:
                Quarantine(identity, snapshot, AuditReasonCodes.LedgerEmptyNotAuthorised, Codes.PrefixChanged, damaged: true);
                throw new Stop(AuditReasonCodes.LedgerEmptyNotAuthorised);
        }

        if (!snapshot.IsClean)
        {
            Quarantine(identity, snapshot, AuditReasonCodes.LedgerVerifyFailed, snapshot.FirstError?.Code, damaged: true);
            throw new Stop(AuditReasonCodes.LedgerVerifyFailed);
        }

        if (tip is null || tip.LedgerId != identity.LedgerId || !_ledger.TipFits(tip))
        {
            // The chain is sound but it is not the chain this writer left behind: entries were cut off or the file was replaced. A missing tip record is treated the same way,
            // because it exists from the day the ledger was set up.
            Quarantine(identity, snapshot, AuditReasonCodes.LedgerVerifyFailed, Codes.PrefixChanged, damaged: true);
            throw new Stop(AuditReasonCodes.LedgerVerifyFailed);
        }

        return snapshot;
    }

    /// <summary>True when the ledger still holds the end this writer last saw. A ledger may be longer (the writer died before it could note the new end).</summary>
    public static bool TipFits(KnownTip tip, LedgerScan scan) => tip.Sequence < 0 || (tip.Sequence < scan.Records.Count && scan.Records[(int)tip.Sequence].EntryHash == tip.EntryHash);

    /// <summary>
    /// A sound report is never needed and never a permission. A bad one stops the writer, and it stays stopped until a newer report has really checked the same property and
    /// found nothing wrong with it. A smaller check, or one that could not read its input, clears nothing.
    /// </summary>
    private void CheckVerifierReport(LedgerIdentity identity)
    {
        string? status;
        try
        {
            status = string.IsNullOrWhiteSpace(_options.VerifierReportPath) ? _reports.KnownStop(identity.LedgerId) : _reports.StopReason(_options.VerifierReportPath, identity.LedgerId);
        }
        catch (Exception ex) when (ex is StrictFormatException or IOException or UnauthorizedAccessException or KeyNotFoundException or InvalidCastException or NullReferenceException)
        {
            throw new Stop(AuditReasonCodes.VerifierReportBlocks);
        }

        if (status is not null)
        {
            if (status is "INVALID" or "CHECKPOINT_MISMATCH")
            {
                Quarantine(identity, _ledger.Check(identity.LedgerPath), AuditReasonCodes.VerifierReportBlocks, status, damaged: status == "INVALID");
            }

            throw new Stop(AuditReasonCodes.VerifierReportBlocks);
        }
    }

    private async Task CheckRegisterAsync(GovernanceDecisionRecord decision)
    {
        GovernanceDecisionRecord? stored;
        try
        {
            stored = await _register.FindAsync(decision.GovernanceDecisionId, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception)
        {
            throw new Stop(AuditReasonCodes.RegisterUnavailable);
        }

        if (stored is null)
        {
            throw new Stop(AuditReasonCodes.DecisionNotFound);
        }

        if (stored.LatestPersistenceStatus != LedgerPersistenceStatus.AttemptPending || !stored.HasSameContentAs(decision))
        {
            throw new Stop(AuditReasonCodes.RegisterStateForbids);
        }
    }

    private LedgerWriteResult Write(GovernanceDecisionRecord decision, LedgerIdentity identity, LedgerCheck snapshot, Stopwatch clock)
    {
        var evaluationError = decision.RecordKind == GovernanceRecordKind.EvaluationError;
        IReadOnlyList<Dictionary<string, object?>> template;
        try
        {
            if (decision.PreparedRecords is null || Hashing.Sha256Hex(System.Text.Encoding.UTF8.GetBytes(decision.PreparedRecords)) != decision.PreparedRecordsHash)
            {
                return Refused(AuditReasonCodes.RecordContractInvalid);
            }

            template = AuditContract.ReadTemplate(decision.PreparedRecords, decision.GovernanceDecisionId, evaluationError);
        }
        catch (StrictFormatException)
        {
            return Refused(AuditReasonCodes.RecordContractInvalid);
        }

        // Idempotency: what is already in the ledger for this decision?
        var expected = template.ToDictionary(p => AuditContract.RoleOf(p)!, StringComparer.Ordinal);
        var present = new Dictionary<string, LedgerRecord>(StringComparer.Ordinal);
        if (_ledger.RecordsOf(decision.GovernanceDecisionId) is not { } stored)
        {
            return Refused(AuditReasonCodes.LedgerUnreadable); // the file changed under our gate a moment ago. The next attempt checks all of it again
        }

        foreach (var entry in stored)
        {
            var role = AuditContract.RoleOf(entry.Payload);
            if (role is null || !expected.ContainsKey(role) || !SameFacts(expected[role], entry.Payload))
            {
                Quarantine(identity, snapshot, AuditReasonCodes.LedgerDecisionConflict, role, damaged: false);
                return Refused(AuditReasonCodes.LedgerDecisionConflict);
            }

            if (!present.TryAdd(role, entry))
            {
                Quarantine(identity, snapshot, AuditReasonCodes.DuplicateDecision, role, damaged: false);
                return Refused(AuditReasonCodes.DuplicateDecision);
            }
        }

        var alreadyThere = present.Count;
        // Late = not the first try, or a first try long after the decision (the writer was off then).
        var late = decision.AttemptCount > 1 || _time.GetUtcNow() - decision.RecordedAt > LateAfter;
        var size = snapshot.SizeBytes;
        var last = _ledger.Tip;
        foreach (var payload in template)
        {
            var role = AuditContract.RoleOf(payload)!;
            if (present.ContainsKey(role))
            {
                continue;
            }

            if (clock.Elapsed >= _options.AttemptLimit)
            {
                return present.Count == 0 ? Refused(AuditReasonCodes.VerifyTimeout) : new(LedgerPersistenceStatus.Partial, AuditReasonCodes.Partial, present.Count);
            }

            payload["recordedLate"] = late;
            if (late)
            {
                payload["delayReasonCode"] = alreadyThere > 0 ? "OUTCOME_UNCONFIRMED_RESOLVED" : "LEDGER_UNAVAILABLE";
            }

            if (role == AuditContract.Summary)
            {
                payload["conditionsExpected"] = (long)AuditContract.Conditions.Count;
                payload["conditionsRecorded"] = (long)present.Count;
                foreach (var condition in AuditContract.Conditions)
                {
                    payload[AuditContract.EntryReferenceKey(condition)] = present[condition].EntryId;
                }
            }

            if (AuditContract.FirstViolation(payload) is not null)
            {
                return present.Count == alreadyThere && alreadyThere == 0 ? Refused(AuditReasonCodes.RecordContractInvalid) : new(LedgerPersistenceStatus.Partial, AuditReasonCodes.RecordContractInvalid, present.Count);
            }

            string? entryId = null;
            try
            {
                entryId = _appender.Append(identity.LedgerPath, _options.IdentityLabel, decision.GovernanceDecisionId, payload);
            }
            catch (Exception)
            {
                // Fall through: the file itself says what happened.
            }

            // Read back what is really in the file. The appender's answer is only compared with it, never believed.
            var (added, status) = ReadBack(identity.LedgerPath, size, last, decision.GovernanceDecisionId, payload);
            if (status == Tail.Nothing)
            {
                return present.Count == 0 ? Refused(AuditReasonCodes.LedgerAppendFailed) : new(LedgerPersistenceStatus.Partial, AuditReasonCodes.LedgerAppendFailed, present.Count);
            }

            if (status == Tail.Unreadable)
            {
                return new(LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed, 0);
            }

            if (status == Tail.Wrong || (entryId is not null && entryId != added!.EntryId))
            {
                Quarantine(identity, _ledger.Check(identity.LedgerPath), AuditReasonCodes.AppendUnconfirmed, "UNEXPECTED_TAIL", damaged: true);
                return new(LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed, 0);
            }

            size += added!.Length + 1;
            last = added;
            present[role] = added;
            _custody.SaveTip(new KnownTip(identity.LedgerId, added.Sequence, added.EntryHash, size));
        }

        return new(LedgerPersistenceStatus.Persisted, null, present.Count);
    }

    private enum Tail
    {
        Good,
        Nothing,
        Wrong,
        Unreadable,
    }

    private static (LedgerRecord? Record, Tail Status) ReadBack(string path, long sizeBefore, LedgerRecord? last, string decisionId, Dictionary<string, object?> payload)
    {
        byte[] bytes;
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            if (stream.Length < sizeBefore)
            {
                return (null, Tail.Wrong);
            }

            stream.Seek(sizeBefore, SeekOrigin.Begin);
            bytes = new byte[stream.Length - sizeBefore];
            stream.ReadExactly(bytes);
        }
        catch (FileNotFoundException)
        {
            return (null, Tail.Wrong);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return (null, Tail.Unreadable);
        }

        if (bytes.Length == 0)
        {
            return (null, Tail.Nothing);
        }

        var tail = LedgerScan.ReadTail(bytes, last);
        return tail is { IsClean: true, Records.Count: 1 } && tail.Records[0].DecisionId == decisionId && CanonicalJson.Text(tail.Records[0].Payload) == CanonicalJson.Text(payload)
            ? (tail.Records[0], Tail.Good)
            : (null, Tail.Wrong);
    }

    /// <summary>The facts fixed at decision time must be equal. Facts added at write time (lateness, entry ids, counts) may differ.</summary>
    private static bool SameFacts(IReadOnlyDictionary<string, object?> template, IReadOnlyDictionary<string, object?> stored) =>
        CanonicalJson.Text(template) == CanonicalJson.Text(stored.Where(p => !AuditContract.WriteTimeKeys.Contains(p.Key)).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal));

    private void Quarantine(LedgerIdentity identity, LedgerCheck snapshot, string reason, string? detail, bool damaged) =>
        _custody.PlaceQuarantine(new QuarantineRecord(identity.LedgerId, reason, detail, _time.GetUtcNow(), snapshot.SizeBytes, snapshot.Sha256, damaged));

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;
}
