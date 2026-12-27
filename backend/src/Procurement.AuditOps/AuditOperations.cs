using AuditLedger.Format;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Audit;
using Procurement.Incidents;

namespace Procurement.AuditOps;

public sealed class OperationRefusedException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed record LateCompletionResult(int Attempted, int Persisted, IReadOnlyList<(string DecisionId, string Status, string? Reason)> Results);

/// <summary>What an operator may do with the audit trail. Every step that lifts a stop needs an incident whose recovery was authorised by signed human decisions.</summary>
public sealed class AuditOperations(TimeProvider? time = null)
{
    /// <summary>
    /// The writer reads a ledger of at most 256 MiB, which is about 30,000 decisions (210,000 entries). At two thirds of that, people must plan what comes next.
    /// </summary>
    public const long PlanSuccessorAtEntries = 140_000;

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    public static async Task<RegisterExport> ExportAsync(IGovernanceRegisterMaintenance register, DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        // The time is taken before the rows are read, so a decision saved meanwhile counts as "in flight" and not as missing.
        var rows = await register.ListAsync(cancellationToken).ConfigureAwait(false);
        return new RegisterExport(now, rows.Select(r => new ExportedDecision(r.GovernanceDecisionId, r.RunId, r.RecordKind == GovernanceRecordKind.EvaluationError, r.GovernanceOutcome, r.SealedProposalHash,
            r.EvaluatedAt, r.RecordedAt, r.LatestPersistenceStatus.ToString(), r.ConfirmedCheckpointReference)).ToList());
    }

    /// <summary>
    /// Writes records that did not reach the ledger, oldest first, through the same controlled writer and all its checks. Stops at the first refusal that would stop the rest
    /// too. A decision that the ledger contradicts (conflict or duplicate) is skipped, because trying it again would only place the same quarantine again; ask for it with
    /// <paramref name="retryConflicts"/> once a successor ledger is in use. An attempt that never ended (the process died) is first marked Unconfirmed, and only when it is older than <paramref name="staleAfter"/>.
    /// </summary>
    public async Task<LateCompletionResult> CompleteLateAsync(IGovernanceDecisionRegister register, IGovernanceRegisterMaintenance rows, IAuditLedgerWriter writer, TimeSpan staleAfter, bool retryConflicts = false, CancellationToken cancellationToken = default)
    {
        var results = new List<(string, string, string?)>();
        foreach (var row in (await rows.ListAsync(cancellationToken).ConfigureAwait(false)).Where(r => r.PreparedRecords is not null && r.LatestPersistenceStatus != LedgerPersistenceStatus.Persisted
                     && (retryConflicts || r.LastReasonCode is not (AuditReasonCodes.LedgerDecisionConflict or AuditReasonCodes.DuplicateDecision))))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var from = row.LatestPersistenceStatus;
            if (from is LedgerPersistenceStatus.AttemptPending or LedgerPersistenceStatus.NotAttempted && _time.GetUtcNow() - row.LastUpdatedAt < staleAfter)
            {
                continue; // it may be running right now
            }

            if (from == LedgerPersistenceStatus.AttemptPending)
            {
                var marked = await register.UpdateStatusAsync(row.GovernanceDecisionId, from, LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed, cancellationToken).ConfigureAwait(false);
                if (!marked.IsSuccess)
                {
                    continue;
                }

                from = LedgerPersistenceStatus.Unconfirmed;
            }

            var pending = await register.UpdateStatusAsync(row.GovernanceDecisionId, from, LedgerPersistenceStatus.AttemptPending, null, cancellationToken).ConfigureAwait(false);
            if (RegisteredDecision.From(pending) is not { } decision)
            {
                continue; // somebody else is working on it
            }

            var result = await writer.WriteAsync(decision).ConfigureAwait(false);
            // "NotPersisted" means that nothing of the decision is in the ledger. A refused retry cannot say that when an earlier try left something there, or may have.
            var status = result.Status == LedgerPersistenceStatus.NotPersisted && from is (LedgerPersistenceStatus.Partial or LedgerPersistenceStatus.Unconfirmed) ? from : result.Status;
            var saved = await register.UpdateStatusAsync(row.GovernanceDecisionId, LedgerPersistenceStatus.AttemptPending, status, result.ReasonCode, cancellationToken).ConfigureAwait(false);
            if (!saved.IsSuccess)
            {
                // The ledger may hold it, but the register does not say so. The next run finds it there and writes nothing twice.
                results.Add((row.GovernanceDecisionId, nameof(LedgerPersistenceStatus.Unconfirmed), saved.ReasonCode ?? AuditReasonCodes.RegisterUnavailable));
                break;
            }

            results.Add((row.GovernanceDecisionId, status.ToString(), result.ReasonCode));
            if (result.Status != LedgerPersistenceStatus.Persisted && result.ReasonCode is not AuditReasonCodes.RecordContractInvalid)
            {
                break;
            }
        }

        return new LateCompletionResult(results.Count, results.Count(r => r.Item2 == nameof(LedgerPersistenceStatus.Persisted)), results);
    }

    /// <summary>
    /// Stores, for each persisted decision, the first checkpoint that covers it, but only when the newest report of an unbroken report chain is VALID for this ledger, checked the
    /// checkpoints, and already knew the last of them. The writer's or custodian's own word is never enough.
    /// </summary>
    public static async Task<int> ConfirmCheckpointsAsync(IGovernanceRegisterMaintenance register, string ledgerId, string ledgerPath, string checkpointsPath, string reportsFolder, CancellationToken cancellationToken = default)
    {
        var report = Newest(reportsFolder);
        var checkpoints = EvidenceStore.ReadAll(checkpointsPath).Select(e => (Reference: e.Digest(), Record: LedgerCheckpointRecord.From(e))).ToList();
        if (report.Text("overallStatus") != "VALID" || report.Text("ledgerId") != ledgerId || report.Text("profile") is not ("CHECKPOINTED" or "FULL") || checkpoints.Count == 0
            || !Equals(report.Body["lastCheckpointReference"], checkpoints[^1].Reference))
        {
            throw new OperationRefusedException("OPS_REPORT_DOES_NOT_CONFIRM");
        }

        var bytes = LedgerSnapshot.Take(ledgerPath).Bytes;
        var checkedSize = report.Whole("sizeBytes");
        if (bytes.LongLength < checkedSize || Hashing.Sha256Hex(bytes.AsSpan(0, (int)checkedSize)) != report.Text("ledgerSha256"))
        {
            throw new OperationRefusedException("OPS_LEDGER_CHANGED_SINCE_REPORT");
        }

        var closing = LedgerScan.Read(bytes[..(int)checkedSize]).Records.Where(r => r.DecisionId is not null && AuditContract.RoleOf(r.Payload) is AuditContract.Summary or AuditContract.EvaluationError)
            .GroupBy(r => r.DecisionId!).ToDictionary(g => g.Key, g => g.First().Sequence, StringComparer.Ordinal);
        var confirmed = 0;
        foreach (var row in (await register.ListAsync(cancellationToken).ConfigureAwait(false)).Where(r => r.LatestPersistenceStatus == LedgerPersistenceStatus.Persisted && r.ConfirmedCheckpointReference is null))
        {
            if (closing.TryGetValue(row.GovernanceDecisionId, out var sequence) && checkpoints.FirstOrDefault(c => c.Record.Sequence >= sequence) is { Reference: not null } cover
                && (await register.ConfirmCheckpointAsync(row.GovernanceDecisionId, cover.Reference, cancellationToken).ConfigureAwait(false)).Outcome == RegisterOutcome.Saved)
            {
                confirmed++;
            }
        }

        return confirmed;
    }

    /// <summary>
    /// Opens or updates one incident per kind of error in the newest stored report, and adds the report to it as evidence. New evidence means that approvals given before must be
    /// given again. Returns the incident ids.
    /// </summary>
    public static IReadOnlyList<string> ImportReport(IncidentLog log, string reportsFolder)
    {
        var report = Newest(reportsFolder);
        var ids = new List<string>();
        foreach (var group in report.Findings.Where(f => f["severity"] is "ERROR" or "ALERT").GroupBy(f => (string)f["code"]!))
        {
            var known = log.Read().Incidents.LastOrDefault(i => i.Code == group.Key && i.LedgerId == report.Text("ledgerId") && i.Evidence.Contains(report.Sha256));
            if (known is not null)
            {
                ids.Add(known.IncidentId); // this report was imported before
                continue;
            }

            var id = log.Report(group.Key, "independent-verifier", report.Text("ledgerId"), "report-" + report.Number, group.Count());
            log.AddEvidence(id, "verifier-report", report.Sha256);
            ids.Add(id);
        }

        return ids;
    }

    /// <summary>The only stores this step may touch besides the incident log. Never the ledger, a custody file, a report or the key list: those have their own reviewed ways.</summary>
    private static readonly string[] Repairable = [EvidenceContext.Checkpoint, EvidenceContext.Attestation, EvidenceContext.AttestationCheckpoint];

    /// <summary>
    /// For the incident log, or a checkpoint or attestation file, whose LAST line was cut off by a crash. The cut piece is kept in a file beside it, the complete lines stay
    /// exactly as they are, and an incident records what happened. Refused when anything else is wrong with the file, or when a line that was already confirmed is missing.
    /// Returns the incident id.
    /// </summary>
    public string SetAsideTornLine(IncidentLog log, string? evidencePath)
    {
        var id = string.Empty;
        void Record(string store, TornLine torn)
        {
            id = log.Report("INC_EVIDENCE_LINE_TORN", "evidence-store", null, store);
            log.AddEvidence(id, "torn-line", torn.Sha256);
        }

        try
        {
            if (evidencePath is null)
            {
                Record("incident-log", log.SetAsideTornLine(_time.GetUtcNow())); // this log cannot take the note before it works again
            }
            else
            {
                // The note comes first. If it cannot be made, the file is not shortened.
                _ = EvidenceStore.SetAsideTornLine(evidencePath, TimeSpan.FromSeconds(10), _time.GetUtcNow(),
                    stored => stored[0].Context is var context && Repairable.Contains(context) && stored.All(e => e.Context == context) && IsLinked(stored),
                    torn => Record("store-" + System.Text.RegularExpressions.Regex.Replace(Path.GetFileName(evidencePath), "[^A-Za-z0-9._-]", "_"), torn));
            }
        }
        catch (StrictFormatException ex)
        {
            throw new OperationRefusedException(ex.Code);
        }

        return id;
    }

    /// <summary>Every statement names the digest of the one before it.</summary>
    private static bool IsLinked(IReadOnlyList<EvidenceEnvelope> stored)
    {
        string? previous = null;
        foreach (var e in stored)
        {
            var named = e.Context switch
            {
                EvidenceContext.Checkpoint => LedgerCheckpointRecord.From(e).PreviousCheckpointReference,
                EvidenceContext.Attestation => AttestationRecord.From(e).PreviousAttestationDigest,
                _ => AttestationCheckpointRecord.From(e).PreviousReference,
            };
            if (named != previous)
            {
                return false;
            }

            previous = e.Digest();
        }

        return true;
    }

    /// <summary>Records the newest verifier report as proof of recovery. The ledger in use comes from its custody record, not from the operator.</summary>
    public static Incident RecordVerification(LedgerCustody custody, IncidentLog log, string incidentId, string reportsFolder) =>
        log.RecordVerification(incidentId, reportsFolder, (custody.Identity() ?? throw new OperationRefusedException("OPS_NO_LEDGER_IDENTITY")).LedgerPath);

    /// <summary>Ties an incident to the present quarantine. Only people who approve AFTER this step have approved lifting exactly this quarantine.</summary>
    public static void LinkQuarantine(LedgerCustody custody, IncidentLog log, string incidentId) =>
        log.AddEvidence(incidentId, "quarantine", custody.QuarantineDigest() ?? throw new OperationRefusedException("OPS_NOT_QUARANTINED"));

    private static StoredReport Newest(string folder)
    {
        try
        {
            return ReportChain.Load(folder).LastOrDefault() ?? throw new OperationRefusedException("OPS_NO_REPORT");
        }
        catch (StrictFormatException)
        {
            throw new OperationRefusedException("OPS_REPORTS_NOT_INTACT");
        }
    }

    /// <summary>
    /// Lifts a quarantine on a ledger that is itself sound (for example an unexplained duplicate that people have examined). It needs an authorised incident for this ledger, given
    /// after the quarantine began, and the ledger is read again right now. A damaged ledger can never be released: it needs a successor.
    /// </summary>
    public void LiftQuarantine(LedgerCustody custody, IncidentLog log, string incidentId)
    {
        using var gate = DurableFile.TakeGate(custody.GatePath, TimeSpan.FromSeconds(10)) ?? throw new OperationRefusedException("OPS_LEDGER_IN_USE");
        var quarantine = custody.Quarantine() ?? throw new OperationRefusedException("OPS_NOT_QUARANTINED");
        var identity = custody.Identity() ?? throw new OperationRefusedException("OPS_NO_LEDGER_IDENTITY");
        var incident = RequireAuthorised(custody, log, incidentId, quarantine);
        var snapshot = LedgerSnapshot.Take(identity.LedgerPath);
        var scan = LedgerScan.Read(snapshot.Bytes);
        var tip = custody.Tip();
        var neverUsed = snapshot.State == LedgerFileState.Empty && tip is { Sequence: < 0 }; // set up, but nothing was ever written
        if (quarantine.LedgerDamaged || !(scan.IsClean || neverUsed) || tip is null || !GovernanceAuditLedgerWriter.TipFits(tip, scan))
        {
            throw new OperationRefusedException("OPS_LEDGER_NEEDS_SUCCESSOR");
        }

        custody.LiftQuarantine(Authorisation(incident), _time.GetUtcNow());
    }

    /// <summary>Starts a new ledger after an incident. The old file stays as it is. The people who authorised the recovery must have named this exact successor.</summary>
    public LedgerIdentity StartSuccessor(LedgerCustody custody, IncidentLog log, string incidentId, string successorLedgerId, string successorPath)
    {
        var quarantine = custody.Quarantine() ?? throw new OperationRefusedException("OPS_NOT_QUARANTINED");
        var incident = RequireAuthorised(custody, log, incidentId, quarantine);
        if (incident.SuccessorLedgerId != successorLedgerId)
        {
            throw new OperationRefusedException("OPS_SUCCESSOR_NOT_AUTHORISED");
        }

        // An earlier try may have died half way. Then the same signed authorisation finishes it.
        var identity = custody.ResumeSuccessor(successorLedgerId, successorPath, quarantine.LedgerId)
            ? custody.Identity()!
            : custody.Initialise(successorLedgerId, successorPath, _time.GetUtcNow(), Authorisation(incident));
        custody.LiftQuarantine(Authorisation(incident), _time.GetUtcNow());
        return identity;
    }

    private static Incident RequireAuthorised(LedgerCustody custody, IncidentLog log, string incidentId, QuarantineRecord quarantine)
    {
        var view = log.Read();
        var incident = view.Incidents.FirstOrDefault(i => i.IncidentId == incidentId) ?? throw new OperationRefusedException("INC_NOT_FOUND");
        // Two people are always needed here, also when the incident's own class would accept one.
        if (view.Problems.Contains("INC_LOG_BROKEN") || incident.LedgerId != quarantine.LedgerId || incident.State is not (IncidentState.RecoveryAuthorised or IncidentState.RecoveryVerified)
            || incident.AuthorisedAt is not { } at || at <= quarantine.Since || IncidentLog.DifferentPeople(incident.Approvals) < 2 || !log.ApproversAreActive(incident)
            || custody.QuarantineDigest() is not { } digest || !incident.Evidence.Contains(digest))
        {
            throw new OperationRefusedException("OPS_RECOVERY_NOT_AUTHORISED");
        }

        return incident;
    }

    private static string Authorisation(Incident i) => $"{i.IncidentId}:{i.EvidenceDigest}";
}
