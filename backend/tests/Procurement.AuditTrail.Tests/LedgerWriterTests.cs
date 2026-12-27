using System.Diagnostics;
using System.Text;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Procurement.Api.GovernanceAudit;
using Procurement.Api.Tests.GovernanceAudit;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using SuperSemantics.Vsl;

namespace Procurement.AuditTrail.Tests;

/// <summary>Phase 3: the ledger writer against real ledger files written by the real VSL SDK, with the real register database. Only broken appends are simulated.</summary>
public class LedgerWriterTests
{
    // ---------- normal work ----------

    [Fact]
    public async Task A_decision_becomes_seven_correct_records_and_only_then_is_called_persisted()
    {
        await using var w = new TrailWorld();

        var (status, id) = await w.DecideAsync(w.Writer());

        Assert.Equal(LedgerPersistenceStatus.Persisted, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.PersistedCheckpointPending, status.Completeness); // never "Complete": nobody has witnessed or verified it yet
        Assert.Null(status.ReasonCode);
        var scan = w.Scan();
        Assert.True(scan.IsClean, scan.FirstError?.Code);
        Assert.Equal(["INV-03", "INV-01", "INV-02", "INV-04", "PRE-01", "PRE-02", "SUMMARY"], scan.Records.Select(r => AuditContract.RoleOf(r.Payload)));
        Assert.All(scan.Records, r => Assert.Equal(id, r.DecisionId));
        Assert.All(scan.Records, r => Assert.Null(AuditContract.FirstViolation(r.Payload)));
        var summary = scan.Records[^1];
        Assert.Equal(6, summary.Whole("conditionsRecorded"));
        Assert.All(AuditContract.Conditions.Select((c, i) => (c, i)), x => Assert.Equal(scan.Records[x.i].EntryId, summary.Text(AuditContract.EntryReferenceKey(x.c))));
        Assert.False(summary.Flag("recordedLate"));
        Assert.False(summary.Flag("procurementApproved"));
        Assert.False(summary.Flag("purchaseOrderCreated"));
        Assert.True(new VerbaLedger(new JsonlLedgerStore(w.LedgerPath)).VerifyIntegrity()); // the vendor's own check agrees
        Assert.Equal(LedgerPersistenceStatus.Persisted, await w.StoredStatusAsync(id));
    }

    [Fact]
    public async Task A_denied_decision_is_recorded_as_denied()
    {
        await using var w = new TrailWorld();

        var (status, _) = await w.DecideAsync(w.Writer(), new FakeEvidence { SupplierStatus = SupplierComplianceStatus.Suspended });

        Assert.Equal(LedgerPersistenceStatus.Persisted, status.Persistence);
        Assert.Equal("Denied", w.Scan().Records[^1].Text("governanceOutcome"));
        Assert.Contains(w.Scan().Records, r => r.Text("conditionCode") == "INV-01" && r.Flag("passed") == false);
    }

    [Fact]
    public async Task An_evaluation_that_failed_is_recorded_as_one_error_record_without_an_outcome()
    {
        await using var w = new TrailWorld();

        var status = await w.Recorder(w.Writer()).RecordAsync(new GovernanceAuditInput(Guid.NewGuid().ToString("D"), "run-1", null));

        Assert.Equal(LedgerPersistenceStatus.Persisted, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.EvaluationIncomplete, status.Completeness);
        var record = Assert.Single(w.Scan().Records);
        Assert.Equal(AuditContract.EvaluationError, AuditContract.RoleOf(record.Payload));
        Assert.Null(record.Text("governanceOutcome"));
    }

    [Fact]
    public void A_whole_gamma_value_is_written_as_a_float_so_its_hash_never_depends_on_its_value()
    {
        const string json = """[{"recordType":"evaluation_error","schemaVersion":1,"governanceDecisionId":"x","reasonCode":"E","recommendationOnly":true,"procurementApproved":false,"purchaseOrderCreated":false,"gammaHat":2}]""";

        var payload = AuditContract.ReadTemplate(json, "x", evaluationError: true)[0];

        Assert.IsType<double>(payload["gammaHat"]);
        Assert.IsType<long>(payload["schemaVersion"]);
    }

    [Fact]
    public async Task Twenty_decisions_at_once_all_reach_the_ledger_and_the_chain_is_sound()
    {
        await using var w = new TrailWorld();
        var writer = w.Writer();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => w.DecideAsync(writer, total: TimeSpan.FromSeconds(60))));

        Assert.All(results, r => Assert.True(r.Status.Persistence == LedgerPersistenceStatus.Persisted, r.Status.ReasonCode));
        var scan = w.Scan();
        Assert.True(scan.IsClean, scan.FirstError?.Code);
        Assert.Equal(140, scan.Records.Count);
        Assert.All(scan.Records.Chunk(7), seven => Assert.Single(seven.Select(r => r.DecisionId).Distinct())); // no decision is mixed with another
    }

    [Fact]
    public async Task Two_writers_on_the_same_ledger_take_turns_and_the_chain_is_sound()
    {
        await using var w = new TrailWorld();
        var (a, b) = (w.Writer(), w.Writer());

        var results = await Task.WhenAll(Enumerable.Range(0, 12).Select(i => w.DecideAsync(i % 2 == 0 ? a : b, total: TimeSpan.FromSeconds(60))));

        Assert.All(results, r => Assert.Equal(LedgerPersistenceStatus.Persisted, r.Status.Persistence));
        Assert.True(w.Scan().IsClean);
        Assert.Equal(84, w.Scan().Records.Count);
    }

    // ---------- never twice, never unregistered ----------

    private static async Task<RegisteredDecision> PendingAsync(TrailWorld w, string id)
    {
        await using var db = w.Contexts().CreateDbContext();
        await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(db.Database, "UPDATE GovernanceDecisionRecords SET LatestPersistenceStatus = 'Unconfirmed' WHERE GovernanceDecisionId = {0}", id);
        return RegisteredDecision.From(await w.Register().UpdateStatusAsync(id, LedgerPersistenceStatus.Unconfirmed, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))!;
    }

    [Fact]
    public async Task Writing_the_same_decision_again_adds_nothing_and_answers_persisted()
    {
        await using var w = new TrailWorld();
        var writer = w.Writer();
        var (_, id) = await w.DecideAsync(writer);
        var before = w.LedgerBytes;

        var again = await writer.WriteAsync(await PendingAsync(w, id));

        Assert.Equal(new LedgerWriteResult(LedgerPersistenceStatus.Persisted, null, 7), again);
        Assert.Equal(before, w.LedgerBytes);
    }

    [Fact]
    public void A_decision_that_the_register_did_not_confirm_cannot_be_offered_to_the_writer()
    {
        Assert.Null(RegisteredDecision.From(null));
        Assert.Null(RegisteredDecision.From(new RegisterResult(RegisterOutcome.Unavailable, null, "X")));
        Assert.Null(RegisteredDecision.From(new RegisterResult(RegisterOutcome.Saved, null, null)));
        Assert.Null(RegisteredDecision.From(new RegisterResult(RegisterOutcome.Saved, new GovernanceDecisionRecord { GovernanceDecisionId = "x", RecordKind = GovernanceRecordKind.Evaluated, RecordedAt = default }, null)));
        Assert.Empty(typeof(RegisteredDecision).GetConstructors());
    }

    [Fact]
    public async Task The_writer_asks_the_register_itself_and_refuses_a_decision_the_register_no_longer_calls_pending()
    {
        await using var w = new TrailWorld();
        var writer = w.Writer();
        var (_, id) = await w.DecideAsync(writer);
        var pending = await PendingAsync(w, id);
        await w.Register().UpdateStatusAsync(id, LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.NotPersisted, null, CancellationToken.None);

        var result = await writer.WriteAsync(pending);

        Assert.Equal(AuditReasonCodes.RegisterStateForbids, result.ReasonCode);
        Assert.Equal(7, w.Scan().Records.Count);
    }

    [Fact]
    public async Task Prepared_records_that_were_changed_in_the_register_are_not_written()
    {
        await using var w = new TrailWorld();
        var (_, id) = await w.DecideAsync(writer: null);
        await using (var db = w.Contexts().CreateDbContext())
        {
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(db.Database, "UPDATE GovernanceDecisionRecords SET PreparedRecords = replace(PreparedRecords, '\"passed\":true', '\"passed\":false'), LatestPersistenceStatus = 'Unconfirmed'");
        }

        var pending = RegisteredDecision.From(await w.Register().UpdateStatusAsync(id, LedgerPersistenceStatus.Unconfirmed, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))!;
        var result = await w.Writer().WriteAsync(pending);

        Assert.Equal(new LedgerWriteResult(LedgerPersistenceStatus.NotPersisted, AuditReasonCodes.RecordContractInvalid, 0), result);
        Assert.Empty(w.LedgerBytes);
    }

    // ---------- a ledger that is not sound ----------

    [Theory]
    [InlineData("middle record changed", "WRT_VERIFY_FAILED")]
    [InlineData("last line cut", "WRT_VERIFY_FAILED")]
    [InlineData("final newline missing", "WRT_VERIFY_FAILED")]
    [InlineData("end cut off cleanly", "WRT_VERIFY_FAILED")]
    [InlineData("whole chain recalculated", "WRT_VERIFY_FAILED")]
    [InlineData("emptied", "WRT_LEDGER_EMPTY_NOT_AUTHORISED")]
    [InlineData("deleted", "WRT_LEDGER_ABSENT")]
    public async Task An_unsound_ledger_is_never_extended_or_repaired_it_is_quarantined_and_stays_so_after_a_restart(string damage, string reason)
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(2);
        var lines = w.Lines();
        switch (damage)
        {
            case "middle record changed": w.WriteLines(lines.Select((l, i) => i == 4 ? l.Replace("\"passed\": true", "\"passed\": false") : l)); break;
            case "last line cut": File.WriteAllBytes(w.LedgerPath, w.LedgerBytes[..^50]); break;
            case "final newline missing": File.WriteAllBytes(w.LedgerPath, w.LedgerBytes[..^1]); break;
            case "end cut off cleanly": w.WriteLines(lines[..7]); break;
            case "whole chain recalculated": w.RewriteWholeChain(3, p => p["passed"] = false); break;
            case "emptied": File.WriteAllBytes(w.LedgerPath, []); break;
            case "deleted": File.Delete(w.LedgerPath); break;
        }

        var before = File.Exists(w.LedgerPath) ? w.LedgerBytes : null;

        var (status, id) = await w.DecideAsync(w.Writer());

        Assert.Equal(RegisterStatus.Recorded, status.Register); // the decision itself is safe in the register
        Assert.Equal(LedgerPersistenceStatus.NotPersisted, status.Persistence);
        Assert.Equal(reason, status.ReasonCode);
        Assert.True(w.Custody.Quarantine()!.LedgerDamaged);
        Assert.Equal(before, File.Exists(w.LedgerPath) ? w.LedgerBytes : null); // not one byte was touched, and no new file appeared
        var (after, _) = await w.DecideAsync(w.Writer()); // a new writer = a restart
        Assert.Equal(AuditReasonCodes.LedgerQuarantined, after.ReasonCode);
        Assert.Equal(LedgerPersistenceStatus.NotPersisted, await w.StoredStatusAsync(id));
    }

    [Fact]
    public async Task A_quarantine_file_that_cannot_be_read_also_stops_the_writer()
    {
        await using var w = new TrailWorld();
        File.WriteAllText(w.Custody.QuarantinePath, "not json");

        var (status, _) = await w.DecideAsync(w.Writer());

        Assert.Equal(AuditReasonCodes.LedgerQuarantined, status.ReasonCode);
        Assert.Empty(w.LedgerBytes);
    }

    [Fact]
    public async Task A_ledger_that_nobody_set_up_is_never_created()
    {
        await using var w = new TrailWorld(initialise: false);

        var (status, _) = await w.DecideAsync(w.Writer());

        Assert.Equal(AuditReasonCodes.LedgerLocationMismatch, status.ReasonCode);
        Assert.False(File.Exists(w.LedgerPath));
    }

    [Fact]
    public async Task A_different_path_than_the_one_that_was_set_up_is_refused()
    {
        await using var w = new TrailWorld();
        var other = Path.Combine(w.Folder, "ledger", "other.jsonl");
        File.WriteAllBytes(other, []);

        var (status, _) = await w.DecideAsync(w.Writer(change: o => o.LedgerPath = other));

        Assert.Equal(AuditReasonCodes.LedgerLocationMismatch, status.ReasonCode);
        Assert.Empty(File.ReadAllBytes(other));
    }

    // ---------- limits ----------

    [Fact]
    public async Task A_gate_held_by_another_process_gives_a_quick_refusal_and_no_quarantine()
    {
        await using var w = new TrailWorld();
        using (DurableFile.TakeGate(w.Custody.GatePath, TimeSpan.Zero))
        {
            var (status, _) = await w.DecideAsync(w.Writer(change: o => o.GateLimit = TimeSpan.FromMilliseconds(200)));

            Assert.Equal(LedgerPersistenceStatus.NotPersisted, status.Persistence);
            Assert.Equal(AuditReasonCodes.LockTimeout, status.ReasonCode);
        }

        Assert.Null(w.Custody.Quarantine());
        Assert.Empty(w.LedgerBytes);
    }

    [Fact]
    public async Task When_the_SDK_lock_is_held_the_answer_is_Unconfirmed_in_time_and_the_true_result_is_saved_later()
    {
        await using var w = new TrailWorld();
        var sdkLock = new FileStream(w.LedgerPath + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);

        var (status, id) = await w.DecideAsync(w.Writer(), total: TimeSpan.FromSeconds(3));

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence); // the SDK would wait up to 30 seconds; the request does not
        Assert.Equal(AuditReasonCodes.AppendUnconfirmed, status.ReasonCode);
        Assert.Equal(LedgerPersistenceStatus.AttemptPending, await w.StoredStatusAsync(id));
        sdkLock.Dispose();
        await Eventually(async () => await w.StoredStatusAsync(id) == LedgerPersistenceStatus.Persisted);
        Assert.Equal(7, w.Scan().Records.Count);
    }

    internal static async Task Eventually(Func<Task<bool>> condition)
    {
        var clock = Stopwatch.StartNew();
        while (!await condition())
        {
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(60), "It did not happen in time.");
            await Task.Delay(50);
        }
    }

    [Fact]
    public async Task A_full_queue_refuses_new_work_instead_of_growing()
    {
        await using var w = new TrailWorld();
        using var stop = new ManualResetEventSlim();
        var writer = w.Writer(new Broken { Before = (_, _) => stop.Wait() }, o => o.QueueLimit = 1);
        var first = w.DecideAsync(writer, total: TimeSpan.FromSeconds(3));
        var others = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => w.DecideAsync(writer, total: TimeSpan.FromSeconds(3))));

        Assert.Contains(others.Append(await first), o => o.Status.ReasonCode == AuditReasonCodes.WriterBusy && o.Status.Persistence == LedgerPersistenceStatus.NotPersisted);
        stop.Set();
    }

    // ---------- appends that go wrong ----------

    /// <summary>The real SDK appender with a fault added at one chosen record.</summary>
    internal sealed class Broken : ILedgerAppender
    {
        private readonly SdkLedgerAppender _real = new();
        private int _calls;

        public int At { get; init; } = 1;

        public Action<string, int>? Before { get; init; }

        public Action<string>? After { get; init; }

        public Func<string, string>? Instead { get; init; }

        public string Append(string ledgerPath, string identityLabel, string decisionId, IReadOnlyDictionary<string, object?> payload)
        {
            var hit = ++_calls == At;
            if (hit)
            {
                Before?.Invoke(ledgerPath, _calls);
                if (Instead is not null)
                {
                    return Instead(ledgerPath);
                }
            }

            var id = _real.Append(ledgerPath, identityLabel, decisionId, payload);
            if (hit)
            {
                After?.Invoke(ledgerPath);
            }

            return id;
        }
    }

    [Fact]
    public async Task A_failure_before_the_first_append_is_NotPersisted_and_the_ledger_stays_empty()
    {
        await using var w = new TrailWorld();

        var (status, _) = await w.DecideAsync(w.Writer(new Broken { Before = (_, _) => throw new IOException("disk") }));

        Assert.Equal(LedgerPersistenceStatus.NotPersisted, status.Persistence);
        Assert.Equal(AuditReasonCodes.LedgerAppendFailed, status.ReasonCode);
        Assert.Empty(w.LedgerBytes);
        Assert.Null(w.Custody.Quarantine());
    }

    [Fact]
    public async Task A_failure_at_the_fourth_append_is_Partial_and_later_only_the_missing_records_are_added_and_marked_late()
    {
        await using var w = new TrailWorld();
        var (status, id) = await w.DecideAsync(w.Writer(new Broken { At = 4, Before = (_, _) => throw new IOException("disk") }));
        Assert.Equal(LedgerPersistenceStatus.Partial, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.Partial, status.Completeness);
        var first = w.LedgerBytes;
        Assert.Equal(3, w.Scan().Records.Count);

        var late = await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);

        Assert.Equal((1, 1), (late.Attempted, late.Persisted));
        Assert.Equal(LedgerPersistenceStatus.Persisted, await w.StoredStatusAsync(id));
        Assert.True(w.LedgerBytes.AsSpan().StartsWith(first)); // nothing that was there changed
        var records = w.Scan().Records;
        Assert.Equal([false, false, false, true, true, true, true], records.Select(r => r.Flag("recordedLate")!.Value));
        Assert.All(records.Skip(3), r => Assert.Equal("OUTCOME_UNCONFIRMED_RESOLVED", r.Text("delayReasonCode")));
        await w.ExportAsync();
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Full, change: r => r with { Profile = VerificationProfile.Full, CheckpointsPath = Witness(w) }).Overall);
    }

    private static string Witness(TrailWorld w)
    {
        w.Custodian.Checkpoint(TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, TrailWorld.CustodianLabel);
        return w.CheckpointsPath;
    }

    [Fact]
    public async Task An_append_that_worked_but_then_threw_is_found_in_the_file_and_counted()
    {
        await using var w = new TrailWorld();

        var (status, _) = await w.DecideAsync(w.Writer(new Broken { At = 2, After = _ => throw new IOException("the answer was lost") }));

        Assert.Equal(LedgerPersistenceStatus.Persisted, status.Persistence);
        Assert.Equal(7, w.Scan().Records.Count);
    }

    [Fact]
    public async Task An_append_that_claims_success_but_wrote_nothing_is_not_believed()
    {
        await using var w = new TrailWorld();

        var (status, _) = await w.DecideAsync(w.Writer(new Broken { Instead = _ => Guid.NewGuid().ToString() }));

        Assert.Equal(LedgerPersistenceStatus.NotPersisted, status.Persistence);
        Assert.Empty(w.LedgerBytes);
    }

    [Theory]
    [InlineData("half a line")]
    [InlineData("a stranger's record first")]
    [InlineData("an extra record after")]
    [InlineData("the file shrank")]
    public async Task Anything_unexpected_at_the_end_of_the_file_is_Unconfirmed_and_quarantined(string what)
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        static void Stranger(string path) => new SdkLedgerAppender().Append(path, "stranger", "stranger", new Dictionary<string, object?> { ["x"] = 1 });
        var appender = what switch
        {
            "half a line" => new Broken { Instead = p => { File.AppendAllText(p, "{\"caused_by\": null, \"clu"); throw new IOException("killed"); } },
            "a stranger's record first" => new Broken { Before = (p, _) => Stranger(p) },
            "an extra record after" => new Broken { After = Stranger },
            _ => new Broken { Instead = p => { File.WriteAllBytes(p, File.ReadAllBytes(p)[..100]); throw new IOException("gone"); } },
        };

        var (status, _) = await w.DecideAsync(w.Writer(appender));

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.Unconfirmed, status.Completeness);
        Assert.NotNull(w.Custody.Quarantine());
        Assert.Equal(AuditReasonCodes.LedgerQuarantined, (await w.DecideAsync(w.Writer())).Status.ReasonCode);
    }

    [Fact]
    public async Task A_decision_whose_ledger_facts_differ_from_the_register_is_refused_and_quarantined_as_a_conflict()
    {
        await using var w = new TrailWorld();
        var (_, id) = await w.DecideAsync(writer: null);
        new SdkLedgerAppender().Append(w.LedgerPath, "x", id, new Dictionary<string, object?> { ["governanceDecisionId"] = id, ["recordType"] = "condition", ["conditionCode"] = "INV-03" });

        var result = await w.Writer().WriteAsync(RegisteredDecision.From(await w.Register().UpdateStatusAsync(id, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))!);

        Assert.Equal(AuditReasonCodes.LedgerDecisionConflict, result.ReasonCode);
        Assert.False(w.Custody.Quarantine()!.LedgerDamaged); // the chain itself is fine: people must explain the record
    }

    // ---------- the verifier's word ----------

    [Theory]
    [InlineData("""{"overallStatus":"INVALID","ledgerId":"test-ledger-1","blocksAppend":true}""", true, true)]
    [InlineData("""{"overallStatus":"INCOMPLETE","ledgerId":"test-ledger-1","blocksAppend":true}""", true, false)]
    [InlineData("""{"overallStatus":"INCOMPLETE","ledgerId":"test-ledger-1","blocksAppend":false}""", false, false)]
    [InlineData("""{"overallStatus":"VALID","ledgerId":"test-ledger-1"}""", true, false)]
    [InlineData("""{"overallStatus":"INVALID","ledgerId":"another-ledger","blocksAppend":true}""", false, false)]
    [InlineData("not a report", true, false)]
    public async Task A_bad_or_unreadable_verifier_report_stops_the_writer_and_a_good_one_is_never_a_permission(string report, bool refused, bool quarantined)
    {
        await using var w = new TrailWorld();
        var path = Path.Combine(w.ReportsFolder, "latest.json");
        File.WriteAllText(path, report);

        var (status, _) = await w.DecideAsync(w.Writer(change: o => o.VerifierReportPath = path));

        Assert.Equal(refused ? AuditReasonCodes.VerifierReportBlocks : null, status.ReasonCode);
        Assert.Equal(quarantined, w.Custody.Quarantine() is not null);
        Assert.Equal(refused ? 0 : 7, w.Scan().Records.Count);
    }

    // ---------- a process that is really killed ----------

    [Fact]
    public async Task After_a_real_kill_during_writing_nothing_is_lost_doubled_or_falsely_called_persisted()
    {
        await using var w = new TrailWorld();
        const int decisions = 120; // far more work than can be done between reaching the kill point and the kill
        for (var i = 0; i < decisions; i++)
        {
            await w.DecideAsync(writer: null);
        }

        string[] command = ["complete-late", "--audit-db", w.DatabasePath, "--custody", Path.Combine(w.Folder, "custody"), "--ledger", w.LedgerPath];
        await using (var db = w.Contexts().CreateDbContext())
        {
            // The command leaves young rows alone, because their request may still be running. These are made old.
            await Microsoft.EntityFrameworkCore.RelationalDatabaseFacadeExtensions.ExecuteSqlRawAsync(db.Database, "UPDATE GovernanceDecisionRecords SET LastUpdatedAt = '2026-01-01 00:00:00+00:00'");
        }

        using (var process = TrailWorld.Start("Procurement.AuditOps", null, command))
        {
            var killed = await w.KillWhenLedgerReachesAsync(process, 20_000, TimeSpan.FromSeconds(60));
            Assert.True(killed, "The process finished before it could be killed: " + (killed ? "" : await process.StandardError.ReadToEndAsync()));
            await process.WaitForExitAsync();
        }

        await w.WaitUntilNoWriterAsync();

        var rows = await w.Register().ListAsync(CancellationToken.None);
        var scan = w.Scan();
        Assert.Contains(rows, r => r.LatestPersistenceStatus != LedgerPersistenceStatus.Persisted); // the kill really came in the middle
        foreach (var row in rows.Where(r => r.LatestPersistenceStatus == LedgerPersistenceStatus.Persisted))
        {
            Assert.Equal(7, scan.Records.Count(r => r.DecisionId == row.GovernanceDecisionId)); // "persisted" was true
        }

        // Restart: the operating system released the gate, and the unfinished work is completed.
        if (scan.IsClean)
        {
            var late = await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);
            Assert.Equal(late.Attempted, late.Persisted);
            var after = w.Scan();
            Assert.True(after.IsClean);
            Assert.Equal(decisions * 7, after.Records.Count);
            Assert.All(after.Records.GroupBy(r => r.DecisionId), g => Assert.Equal(7, g.Select(r => AuditContract.RoleOf(r.Payload)).Distinct().Count()));
        }
        else
        {
            // A kill inside one write call can leave a cut line. Then the writer must refuse and must not repair.
            Assert.Equal(AuditReasonCodes.LedgerVerifyFailed, (await w.DecideAsync(w.Writer())).Status.ReasonCode);
        }
    }
}
