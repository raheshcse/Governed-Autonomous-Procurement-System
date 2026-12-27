using System.Text;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Audit;

namespace Procurement.AuditTrail.Tests;

/// <summary>Phase 4 (independent verifier) and Phase 5 (checkpoints and reconciliation). The damaged ledgers are made by hand here, not by the writer.</summary>
public class VerifierTests
{
    private static void AssertCode(VerificationReport r, string code) => Assert.Contains(r.Findings, f => f.Code == code);

    private static async Task<TrailWorld> WorldAsync(int decisions = 3, bool witness = true)
    {
        var w = new TrailWorld();
        await w.DecideManyAsync(decisions);
        if (witness)
        {
            await w.WitnessAsync(signed: false);
        }

        await w.ExportAsync();
        return w;
    }

    // ---------- sound evidence ----------

    [Fact]
    public async Task A_sound_ledger_with_checkpoint_and_register_is_VALID_and_says_what_it_did_not_check()
    {
        await using var w = await WorldAsync();
        var before = (w.LedgerBytes, File.ReadAllBytes(w.CheckpointsPath), File.ReadAllBytes(w.ExportPath), File.GetLastWriteTimeUtc(w.LedgerPath));

        var r = w.Verify(VerificationProfile.Full);

        Assert.True(r.Overall == VerificationStatus.Valid, string.Join(",", r.Findings.Select(f => f.Code)));
        Assert.Equal(AuthenticityStatus.NotAssessed, r.Authenticity);
        Assert.Contains("SCOPE_NO_AUTHENTICITY", r.Qualifiers);
        Assert.Equal("NOT_CHECKED", r.Coverage[Property.Authenticity]);
        Assert.Equal(3, r.DecisionsChecked);
        Assert.Equal(0, r.UnwitnessedEntries);
        Assert.False(r.BlocksAppend);
        Assert.Equal(before, (w.LedgerBytes, File.ReadAllBytes(w.CheckpointsPath), File.ReadAllBytes(w.ExportPath), File.GetLastWriteTimeUtc(w.LedgerPath)), new BytesEqual()); // read only
    }

    private sealed class BytesEqual : IEqualityComparer<(byte[], byte[], byte[], DateTime)>
    {
        public bool Equals((byte[], byte[], byte[], DateTime) x, (byte[], byte[], byte[], DateTime) y) => x.Item1.SequenceEqual(y.Item1) && x.Item2.SequenceEqual(y.Item2) && x.Item3.SequenceEqual(y.Item3) && x.Item4 == y.Item4;

        public int GetHashCode((byte[], byte[], byte[], DateTime) x) => 0;
    }

    [Fact]
    public async Task A_smaller_check_never_looks_like_a_bigger_one()
    {
        await using var w = await WorldAsync();

        var local = w.Verify(VerificationProfile.Local);

        Assert.Equal(VerificationStatus.Valid, local.Overall);
        Assert.Contains("SCOPE_LOCAL_ONLY", local.Qualifiers);
        Assert.Equal("NOT_CHECKED", local.Coverage[Property.Checkpoint]);
        Assert.Equal("NOT_CHECKED", local.Coverage[Property.Register]);
        Assert.Contains("not a permission", VerificationReport.Statement);
    }

    // ---------- inputs that are missing ----------

    [Fact]
    public async Task Missing_inputs_are_UNAVAILABLE_and_never_VALID()
    {
        await using var w = await WorldAsync();

        Assert.Equal(VerificationStatus.Unavailable, w.Verify(VerificationProfile.Full, change: r => r with { LedgerPath = w.LedgerPath + ".gone" }).Overall);
        Assert.Equal(VerificationStatus.Unavailable, w.Verify(VerificationProfile.Full, change: r => r with { LedgerPath = w.Folder }).Overall);
        Assert.Equal(VerificationStatus.Unavailable, w.Verify(VerificationProfile.Full, change: r => r with { CheckpointsPath = null }).Overall);
        var register = w.Verify(VerificationProfile.Full, change: r => r with { RegisterExportPath = w.ExportPath + ".gone" });
        Assert.Equal(VerificationStatus.Unavailable, register.Overall);
        Assert.Equal("UNAVAILABLE", register.Coverage[Property.Register]);
        File.WriteAllText(w.ExportPath, "{}");
        Assert.Equal(VerificationStatus.Unavailable, w.Verify(VerificationProfile.Full).Overall);
        Assert.False(File.Exists(w.LedgerPath + ".gone")); // looking for a file never creates it
    }

    [Fact]
    public async Task An_outage_never_hides_damage()
    {
        await using var w = await WorldAsync();
        w.WriteLines(w.Lines().Select((l, i) => i == 2 ? l.Replace("\"passed\": true", "\"passed\": false") : l));

        var r = w.Verify(VerificationProfile.Full, change: x => x with { CheckpointsPath = null, RegisterExportPath = null });

        Assert.Equal(VerificationStatus.Invalid, r.Overall);
        AssertCode(r, "CKPT_STORE_UNAVAILABLE");
    }

    [Fact]
    public async Task An_empty_ledger_is_only_VALID_when_everything_agrees_that_it_should_be_empty()
    {
        await using var w = new TrailWorld();
        await w.ExportAsync();
        File.WriteAllBytes(w.CheckpointsPath, []);

        Assert.Equal(VerificationStatus.Unverifiable, w.Verify(VerificationProfile.Local, save: false).Overall);
        var full = w.Verify(VerificationProfile.Full, save: false);
        Assert.Equal(VerificationStatus.Valid, full.Overall);
        Assert.Contains("EMPTY_EXPECTED_INITIALISED", full.Qualifiers);
        await w.DecideAsync(writer: null); // the register now expects records
        await w.ExportAsync();
        Assert.Equal(VerificationStatus.Incomplete, w.Verify(VerificationProfile.Full, save: false).Overall);
    }

    // ---------- tampering ----------

    [Fact]
    public async Task Damage_blocks_new_writes_through_the_stored_report_and_the_writer_quarantines()
    {
        await using var w = await WorldAsync();
        var good = w.LedgerBytes;
        w.WriteLines(w.Lines().Select((l, i) => i == 5 ? l.Replace("\"passed\": true", "\"passed\": false") : l));
        var r = w.Verify(VerificationProfile.Full);
        Assert.Equal(VerificationStatus.Invalid, r.Overall);
        Assert.True(r.BlocksAppend);
        Assert.Equal(6, r.Findings.First(f => f.Code == Codes.HashMismatch).Line);

        File.WriteAllBytes(w.LedgerPath, good); // even if somebody quietly puts the old bytes back, the report still stands
        var (status, _) = await w.DecideAsync(w.Writer(change: o => o.VerifierReportPath = ReportStore.LatestPath(w.ReportsFolder)));

        Assert.Equal(AuditReasonCodes.VerifierReportBlocks, status.ReasonCode);
        Assert.NotNull(w.Custody.Quarantine());
    }

    [Fact]
    public async Task A_completely_recalculated_chain_passes_the_local_check_but_not_the_checkpoint()
    {
        await using var w = await WorldAsync();
        w.RewriteWholeChain(4, p => p["passed"] = false);

        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Local, save: false).Overall); // the honest limit of a hash chain
        var r = w.Verify(VerificationProfile.Checkpointed, save: false);
        Assert.Equal(VerificationStatus.CheckpointMismatch, r.Overall);
        AssertCode(r, "CKPT_HASH_MISMATCH");
        Assert.True(r.BlocksAppend);
    }

    [Fact]
    public async Task Records_cut_off_the_end_are_found_by_the_checkpoint_the_register_and_the_earlier_report()
    {
        await using var w = await WorldAsync();
        w.Verify(VerificationProfile.Local);
        w.WriteLines(w.Lines()[..14]);

        AssertCode(w.Verify(VerificationProfile.Checkpointed, save: false, change: r => r with { ReportsFolder = null }), "CKPT_SEQUENCE_BEYOND_TIP");
        AssertCode(w.Verify(VerificationProfile.Full, save: false, change: r => r with { ReportsFolder = null }), "REC_DECISION_NOT_PERSISTED");
        var byHistory = w.Verify(VerificationProfile.Local, save: false);
        AssertCode(byHistory, Codes.PrefixChanged);
        Assert.Equal(VerificationStatus.CheckpointMismatch, byHistory.Overall);
    }

    [Fact]
    public async Task What_happens_after_the_last_checkpoint_is_reported_as_unwitnessed()
    {
        await using var w = await WorldAsync(1);
        await w.DecideManyAsync(1);

        var r = w.Verify(VerificationProfile.Checkpointed);

        Assert.Equal(VerificationStatus.Valid, r.Overall);
        Assert.Contains("UNWITNESSED_TAIL", r.Qualifiers);
        Assert.Equal(7, r.UnwitnessedEntries);
    }

    [Fact]
    public async Task An_unfinished_last_line_is_looked_at_again_before_it_is_called_damage()
    {
        await using var w = await WorldAsync();
        var whole = w.LedgerBytes;
        File.WriteAllBytes(w.LedgerPath, whole[..^30]);
        var finishing = Task.Run(async () => { await Task.Delay(300); File.WriteAllBytes(w.LedgerPath, whole); });

        var finished = w.Verify(VerificationProfile.Local, save: false, change: r => r with { RereadDelay = TimeSpan.FromSeconds(2) });
        await finishing;
        Assert.Equal(VerificationStatus.Valid, finished.Overall);

        File.WriteAllBytes(w.LedgerPath, whole[..^30]);
        Assert.Equal(VerificationStatus.Invalid, w.Verify(VerificationProfile.Local, save: false).Overall);
    }

    [Fact]
    public async Task Checking_while_the_writer_is_working_never_reports_damage()
    {
        await using var w = await WorldAsync(1);
        var writing = w.DecideManyAsync(15);
        var statuses = new List<VerificationStatus>();
        while (!writing.IsCompleted)
        {
            statuses.Add(w.Verify(VerificationProfile.Local, save: false).Overall);
        }

        await writing;
        Assert.NotEmpty(statuses);
        Assert.All(statuses, s => Assert.Equal(VerificationStatus.Valid, s));
    }

    // ---------- register comparison ----------

    [Fact]
    public async Task A_record_nobody_registered_is_reported_and_blocks()
    {
        await using var w = await WorldAsync(1);
        new SdkLedgerAppender().Append(w.LedgerPath, "governance-audit-writer", "forged-decision", new Dictionary<string, object?> { ["governanceDecisionId"] = "forged-decision", ["recordType"] = "summary" });
        await Task.Delay(20);
        await w.ExportAsync();

        var r = w.Verify(VerificationProfile.Full);

        Assert.Equal(VerificationStatus.Incomplete, r.Overall);
        AssertCode(r, "REC_UNREGISTERED_ENTRY");
        Assert.True(r.BlocksAppend);
    }

    [Fact]
    public async Task A_missing_decision_is_INCOMPLETE_but_does_not_stop_the_writer_that_must_add_it()
    {
        await using var w = await WorldAsync(1);
        await w.DecideAsync(writer: null);
        await w.ExportAsync();

        var r = w.Verify(VerificationProfile.Full);

        Assert.Equal(VerificationStatus.Incomplete, r.Overall);
        AssertCode(r, "REC_DECISION_NOT_PERSISTED");
        Assert.False(r.BlocksAppend);
    }

    [Fact]
    public async Task A_decision_that_is_still_young_is_in_flight_and_not_missing()
    {
        await using var w = await WorldAsync(1);
        await w.DecideAsync(writer: null);
        await w.ExportAsync();

        var r = w.Verify(VerificationProfile.Full, change: x => x with { WriteGrace = TimeSpan.FromMinutes(5) });

        Assert.Equal(VerificationStatus.Valid, r.Overall);
        AssertCode(r, "REC_IN_FLIGHT");
        Assert.True(r.DecisionsInFlight >= 1);
    }

    public static TheoryData<string, string> Disagreements() => new()
    {
        { "register outcome changed", "REC_OUTCOME_INCONSISTENT" }, { "register hash changed", "REC_FIELD_DISAGREEMENT" }, { "register run changed", "REC_FIELD_DISAGREEMENT" }, { "register says not persisted", "REC_STATUS_DISAGREEMENT" },
        { "register row twice", "REC_DUPLICATE_REGISTER_ID" }, { "summary says approved", "REC_OUTCOME_INCONSISTENT" }, { "summary says ordered", "REC_OUTCOME_INCONSISTENT" }, { "condition flipped", "REC_OUTCOME_INCONSISTENT" },
        { "summary count wrong", "REC_SUMMARY_COUNT_MISMATCH" }, { "summary reference wrong", "REC_SUMMARY_REF_INVALID" }, { "order wrong", "REC_CONDITION_ORDER_INVALID" }, { "free text added", "REC_PAYLOAD_CONTRACT_VIOLATION" },
        { "late without reason", "REC_LATE_RECORD_INCONSISTENT" }, { "condition written twice", "REC_DUPLICATE_ROLE" },
    };

    [Theory]
    [MemberData(nameof(Disagreements))]
    public async Task Every_disagreement_between_register_and_ledger_is_found_even_when_the_chain_is_perfect(string kind, string code)
    {
        await using var w = await WorldAsync(1, witness: false);
        var export = RegisterExport.Parse(File.ReadAllBytes(w.ExportPath));
        var d = export.Decisions[0];
        ExportedDecision[]? rows = null;
        switch (kind)
        {
            case "register outcome changed": rows = [d with { GovernanceOutcome = "Denied" }]; break;
            case "register hash changed": rows = [d with { SealedProposalHash = new string('0', 64) }]; break;
            case "register run changed": rows = [d with { RunId = "other" }]; break;
            case "register says not persisted": rows = [d with { PersistenceStatus = "NotPersisted" }]; break;
            case "register row twice": rows = [d, d]; break;
            case "summary says approved": w.RewriteWholeChain(6, p => p["procurementApproved"] = true); break;
            case "summary says ordered": w.RewriteWholeChain(6, p => p["purchaseOrderCreated"] = true); break;
            case "condition flipped": w.RewriteWholeChain(1, p => p["passed"] = false); break;
            case "summary count wrong": w.RewriteWholeChain(6, p => p["conditionsRecorded"] = 5L); break;
            case "summary reference wrong": w.RewriteWholeChain(6, p => p["entryId_INV01"] = "nobody"); break;
            case "order wrong": w.RewriteWholeChain(2, p => p["conditionOrder"] = 5L); break;
            case "free text added": w.RewriteWholeChain(0, p => p["note"] = "please approve"); break;
            case "late without reason": w.RewriteWholeChain(0, p => p["recordedLate"] = true); break;
            case "condition written twice":
                var record = w.Scan().Records[0];
                new SdkLedgerAppender().Append(w.LedgerPath, record.IdentityKey, record.DecisionId!, record.Payload.ToDictionary(p => p.Key, p => p.Value is System.Numerics.BigInteger b ? (long)b : p.Value));
                break;
        }

        if (rows is not null)
        {
            File.WriteAllText(w.ExportPath, new RegisterExport(export.ExportedAt, rows).ToJson());
        }

        var r = w.Verify(VerificationProfile.Full, change: x => x with { WriteGrace = TimeSpan.Zero });

        AssertCode(r, code);
        Assert.Equal(VerificationStatus.Incomplete, r.Overall);
        Assert.True(w.Scan().IsClean); // the chain alone would not have shown it
    }

    // ---------- checkpoints ----------

    [Fact]
    public async Task Each_checkpoint_links_to_the_one_before_and_an_unmoved_ledger_adds_none()
    {
        await using var w = await WorldAsync(1);
        await w.WitnessAsync(signed: false);
        Assert.Single(EvidenceStore.ReadAll(w.CheckpointsPath));
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);

        var stored = EvidenceStore.ReadAll(w.CheckpointsPath);
        Assert.Equal(2, stored.Count);
        Assert.Equal(stored[0].Digest(), LedgerCheckpointRecord.From(stored[1]).PreviousCheckpointReference);
        Assert.Equal(13, LedgerCheckpointRecord.From(stored[1]).Sequence);
        Assert.Contains(w.Verify(VerificationProfile.Checkpointed).Findings, f => f.Code == "CKPT_UNSIGNED" && f.Severity == FindingSeverity.Note);
    }

    [Theory]
    [InlineData("first removed", "CKPT_REFERENCE_BROKEN")]
    [InlineData("middle removed", "CKPT_REFERENCE_BROKEN")]
    [InlineData("last removed", "CKPT_ROLLBACK_SUSPECTED")]
    [InlineData("all removed", "CKPT_ROLLBACK_SUSPECTED")]
    [InlineData("middle changed", "CKPT_HASH_MISMATCH")]
    [InlineData("swapped", "CKPT_REFERENCE_BROKEN")]
    [InlineData("cut line", "CKPT_STORE_DAMAGED")]
    [InlineData("other ledger", "CKPT_LEDGER_ID_MISMATCH")]
    public async Task Every_change_to_the_checkpoint_store_is_found(string kind, string code)
    {
        await using var w = new TrailWorld();
        for (var i = 0; i < 3; i++)
        {
            await w.DecideManyAsync(1);
            await w.WitnessAsync(signed: false);
        }

        await w.ExportAsync();
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Full).Overall);
        var l = File.ReadAllLines(w.CheckpointsPath);
        string[] changed = kind switch
        {
            "first removed" => l[1..], "middle removed" => [l[0], l[2]], "last removed" => l[..2], "all removed" => [], "swapped" => [l[1], l[0], l[2]],
            "middle changed" => [l[0], l[1].Replace(w.Scan().Records[13].EntryHash, new string('a', 64)), l[2]],
            "other ledger" => l.Select(x => x.Replace("test-ledger-1", "test-ledger-2")).ToArray(), _ => l,
        };
        File.WriteAllText(w.CheckpointsPath, kind == "cut line" ? string.Join("\n", l)[..^10] : string.Concat(changed.Select(x => x + "\n")));

        var r = w.Verify(VerificationProfile.Full);

        AssertCode(r, code);
        Assert.Equal(VerificationStatus.CheckpointMismatch, r.Overall);
        // And it does not go away by itself: the next run still knows what was there before.
        if (kind is "last removed" or "all removed")
        {
            Assert.Equal(VerificationStatus.CheckpointMismatch, w.Verify(VerificationProfile.Full).Overall);
        }
    }

    [Fact]
    public async Task Without_any_checkpoint_a_cut_end_cannot_be_excluded_so_the_result_is_UNVERIFIABLE()
    {
        await using var w = await WorldAsync(1, witness: false);
        File.WriteAllBytes(w.CheckpointsPath, []);

        var r = w.Verify(VerificationProfile.Checkpointed);

        AssertCode(r, "CKPT_NONE_SUPPLIED");
        Assert.Equal(VerificationStatus.Unverifiable, r.Overall);
    }

    [Fact]
    public async Task A_checkpoint_the_register_remembers_but_the_store_lacks_is_found_without_earlier_reports()
    {
        await using var w = await WorldAsync(1);
        w.Verify(VerificationProfile.Full);
        Assert.Equal(1, await AuditOps.AuditOperations.ConfirmCheckpointsAsync(w.Register(), TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, w.ReportsFolder));
        await w.ExportAsync();
        File.WriteAllBytes(w.CheckpointsPath, []);

        AssertCode(w.Verify(VerificationProfile.Full, change: r => r with { ReportsFolder = null }, save: false), "CKPT_REMOVED_SUSPECTED");
    }

    [Fact]
    public async Task A_checkpoint_is_only_confirmed_in_the_register_by_a_VALID_report_about_exactly_this_evidence()
    {
        await using var w = await WorldAsync(2);
        w.Verify(VerificationProfile.Local);
        await Assert.ThrowsAsync<AuditOps.OperationRefusedException>(() => AuditOps.AuditOperations.ConfirmCheckpointsAsync(w.Register(), TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, w.ReportsFolder));
        w.Verify(VerificationProfile.Full);
        await w.DecideManyAsync(1);

        Assert.Equal(2, await AuditOps.AuditOperations.ConfirmCheckpointsAsync(w.Register(), TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, w.ReportsFolder)); // the third is not witnessed yet

        var rows = await w.Register().ListAsync(CancellationToken.None);
        Assert.Equal(2, rows.Count(r => r.ConfirmedCheckpointReference is not null));
        w.RewriteWholeChain(1, p => p["passed"] = false);
        await Assert.ThrowsAsync<AuditOps.OperationRefusedException>(() => AuditOps.AuditOperations.ConfirmCheckpointsAsync(w.Register(), TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, w.ReportsFolder));
    }

    [Fact]
    public async Task Many_custodians_at_once_leave_one_unbroken_chain()
    {
        await using var w = new TrailWorld();
        for (var i = 0; i < 4; i++)
        {
            await w.DecideManyAsync(1);
            await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(() => w.WitnessAsync(signed: false))));
        }

        Assert.Equal(4, EvidenceStore.ReadAll(w.CheckpointsPath).Count);
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed).Overall);
    }

    [Fact]
    public async Task The_checkpoint_store_may_not_live_beside_the_ledger()
    {
        await using var w = await WorldAsync(1);
        var e = Assert.Throws<AuditLedger.Custodian.CustodianException>(() => w.Custodian.Checkpoint(TrailWorld.LedgerId, w.LedgerPath, Path.Combine(w.Folder, "ledger", "c.jsonl"), "x"));
        Assert.Equal("CKPT_STORE_NOT_SEPARATE", e.Code);
    }

    // ---------- reports ----------

    [Theory]
    [InlineData("changed")]
    [InlineData("removed")]
    public async Task Earlier_reports_that_were_changed_or_removed_are_noticed(string kind)
    {
        await using var w = await WorldAsync(1);
        w.Verify(VerificationProfile.Full);
        w.Verify(VerificationProfile.Full);
        var first = Path.Combine(w.ReportsFolder, "report-00000001.json");
        if (kind == "changed")
        {
            File.WriteAllText(first, File.ReadAllText(first).Replace("\"VALID\"", "\"INVALID\""));
        }
        else
        {
            File.Delete(first);
        }

        var r = w.Verify(VerificationProfile.Full);

        AssertCode(r, "VER_REPORT_HISTORY_UNAVAILABLE");
        Assert.NotEqual(VerificationStatus.Valid, r.Overall);
    }

    [Fact]
    public async Task A_report_holds_codes_and_hashes_but_no_payload_values()
    {
        await using var w = await WorldAsync(1);
        w.WriteLines(w.Lines().Select((l, i) => i == 4 ? l.Replace("MFG-001", "SECRET-CENTRE") : l));

        w.Verify(VerificationProfile.Full);

        var text = Encoding.UTF8.GetString(w.LatestReport);
        Assert.DoesNotContain("SECRET", text);
        Assert.DoesNotContain("MFG-001", text);
        Assert.DoesNotContain(w.Folder.Replace("\\", "\\\\"), text);
    }

    // ---------- the real program ----------

    [Fact]
    public async Task The_real_program_gives_exit_code_zero_only_for_VALID()
    {
        await using var w = await WorldAsync(1);
        string[] Args(string ledger, string reports) => ["--ledger-id", TrailWorld.LedgerId, "--ledger", ledger, "--profile", "FULL", "--reports", reports, "--checkpoints", w.CheckpointsPath, "--register-export", w.ExportPath, "--grace-seconds", "0", "--reread-ms", "50"];

        var (ok, output) = await TrailWorld.RunAsync("AuditLedger.Verifier", null, Args(w.LedgerPath, w.ReportsFolder));
        Assert.True(ok == 0, output);
        Assert.Contains("Status: VALID", output);
        Assert.Equal(13, (await TrailWorld.RunAsync("AuditLedger.Verifier", null, Args(w.LedgerPath + ".gone", Path.Combine(w.Folder, "r2")))).Exit);
        var file = Path.Combine(w.Folder, "a-file");
        File.WriteAllText(file, "x");
        Assert.Equal(20, (await TrailWorld.RunAsync("AuditLedger.Verifier", null, Args(w.LedgerPath, file))).Exit); // no stored report, no result
        Assert.Equal(2, (await TrailWorld.RunAsync("AuditLedger.Verifier", null, "--ledger", w.LedgerPath)).Exit);
        w.WriteLines(w.Lines().Select((l, i) => i == 1 ? l.Replace("true", "false") : l));
        Assert.Equal(10, (await TrailWorld.RunAsync("AuditLedger.Verifier", null, Args(w.LedgerPath, w.ReportsFolder))).Exit);
    }
}
