using System.Text;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Procurement.Api.Tests.GovernanceAudit;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;

namespace Procurement.AuditTrail.Tests;

/// <summary>Phase 7: incidents, signed human decisions, quarantine release and recovery.</summary>
public class IncidentTests
{
    private static async Task<(TrailWorld World, IncidentLog Log, string Id)> OpenAsync(string code = "CHAIN_HASH_MISMATCH")
    {
        var w = new TrailWorld();
        w.SetUpKeys();
        var log = w.Incidents();
        await Task.CompletedTask;
        return (w, log, log.Report(code, "independent-verifier", TrailWorld.LedgerId, "report-1"));
    }

    private static string Refusal(Action action) => Assert.Throws<IncidentRefusedException>(action).Code;

    // ---------- classification ----------

    [Theory]
    [InlineData("GOV_EVALUATION_ERROR", FailureClass.GovernanceEvaluation, 1, false)]
    [InlineData("REG_UNAVAILABLE", FailureClass.Infrastructure, 1, false)]
    [InlineData("WRT_LOCK_TIMEOUT", FailureClass.Infrastructure, 1, false)]
    [InlineData("KEY_STORE_UNAVAILABLE", FailureClass.Infrastructure, 1, false)]
    [InlineData("WRT_PARTIAL", FailureClass.AuditPersistence, 1, true)]
    [InlineData("REC_DECISION_NOT_PERSISTED", FailureClass.AuditPersistence, 1, true)]
    [InlineData("REC_UNREGISTERED_ENTRY", FailureClass.AuditPersistence, 2, true)]
    [InlineData("WRT_QUARANTINED", FailureClass.AuditPersistence, 2, true)]
    [InlineData("WRT_VERIFY_FAILED", FailureClass.LedgerIntegrity, 2, true)]
    [InlineData("CHAIN_HASH_MISMATCH", FailureClass.LedgerIntegrity, 2, true)]
    [InlineData("SIG_INVALID", FailureClass.WriterAuthenticity, 2, true)]
    [InlineData("CKPT_HASH_MISMATCH", FailureClass.CheckpointIntegrity, 2, true)]
    [InlineData("SOMETHING_NEW", FailureClass.Unclassified, 2, true)]
    public void Every_problem_has_a_class_and_an_unknown_one_gets_the_strictest_treatment(string code, FailureClass c, int people, bool report)
    {
        var p = IncidentPolicy.For(code);
        Assert.Equal((c, people, report), (p.Class, p.ApprovalsNeeded, p.NeedsVerifierReport));
    }

    [Fact]
    public void Every_reason_code_the_audit_step_can_give_has_a_class()
    {
        var codes = typeof(AuditReasonCodes).GetFields().Where(f => f.IsLiteral).Select(f => (string)f.GetRawConstantValue()!);
        Assert.DoesNotContain(codes, c => IncidentPolicy.For(c).Class == FailureClass.Unclassified);
    }

    // ---------- life cycle ----------

    [Fact]
    public async Task The_same_problem_is_one_incident_that_counts_and_another_problem_is_another_incident()
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;

        Assert.Equal(id, log.Report("CHAIN_HASH_MISMATCH", "independent-verifier", TrailWorld.LedgerId, "report-2", 4));
        Assert.NotEqual(id, log.Report("CKPT_HASH_MISMATCH", "independent-verifier", TrailWorld.LedgerId, "report-2"));

        Assert.Equal(5, log.Find(id)!.Occurrences);
        Assert.Equal(2, log.Read().Incidents.Count);
    }

    [Fact]
    public async Task Free_text_never_enters_an_incident()
    {
        var (w, log, _) = await OpenAsync();
        await using var __ = w;
        Assert.Equal("INC_VALUE_NOT_ALLOWED", Refusal(() => log.Report("CODE", "component", null, "please approve this\n")));
    }

    [Fact]
    public async Task Recovery_needs_acknowledgement_then_two_different_people_then_a_good_report_then_closing()
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        await w.DecideManyAsync(1);

        Assert.Equal("INC_STATE_FORBIDS", Refusal(() => w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice"))); // not even looked at yet
        Assert.Equal("INC_STATE_FORBIDS", Refusal(() => w.Decide(log, id, ReviewAction.Close, "alice")));
        Assert.Equal(IncidentState.UnderReview, w.Decide(log, id, ReviewAction.Acknowledge, "alice").State);
        Assert.Equal(IncidentState.UnderReview, w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice").State); // one person is not enough
        Assert.Equal("INC_SECOND_PERSON_REQUIRED", Refusal(() => w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice")));
        Assert.Equal(IncidentState.RecoveryAuthorised, w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob").State);
        Assert.Equal("INC_STATE_FORBIDS", Refusal(() => w.Decide(log, id, ReviewAction.Close, "alice"))); // authorised is not the same as done
        await w.WitnessAsync();
        await Task.Delay(20);
        w.Verify(VerificationProfile.Full);
        Assert.Equal(IncidentState.RecoveryVerified, log.RecordVerification(id, w.ReportsFolder, w.LedgerPath).State);

        var closed = w.Decide(log, id, ReviewAction.Close, "bob");

        Assert.Equal(IncidentState.Closed, closed.State);
        Assert.Equal(["alice.example", "bob.example"], closed.Approvals.Select(a => a.Reviewer));
        Assert.Empty(log.Read().Problems);
        var again = log.Report("CHAIN_HASH_MISMATCH", "independent-verifier", TrailWorld.LedgerId, "report-9");
        Assert.NotEqual(id, again); // a closed incident is never reopened quietly: a new one points back to it
        Assert.Equal(id, log.Find(again)!.PreviousIncidentId);
    }

    [Fact]
    public async Task Verification_must_be_VALID_wide_enough_for_this_ledger_and_made_after_the_decision()
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        await w.DecideManyAsync(1);
        await w.WitnessAsync();
        w.Verify(VerificationProfile.Full);
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        await Task.Delay(20);

        Assert.Equal("INC_VERIFICATION_INSUFFICIENT", Refusal(() => log.RecordVerification(id, w.ReportsFolder, w.LedgerPath)));
        w.Verify(VerificationProfile.Local);
        Assert.Equal("INC_VERIFICATION_INSUFFICIENT", Refusal(() => log.RecordVerification(id, w.ReportsFolder, w.LedgerPath)));
        Assert.Equal("INC_VERIFICATION_INSUFFICIENT", Refusal(() => log.RecordOtherEvidence(id, "nonsense"u8.ToArray()))); // this kind of problem needs a verifier report
        var fake = Directory.CreateDirectory(Path.Combine(w.Folder, "fake")).FullName;
        File.WriteAllText(Path.Combine(fake, "report-00000001.json"), """{"overallStatus":"VALID","ledgerId":"test-ledger-1","profile":"FULL","startedAt":"2099-01-01T00:00:00.0000000Z"}""");
        Assert.Equal("INC_VERIFICATION_INSUFFICIENT", Refusal(() => log.RecordVerification(id, fake, w.LedgerPath)));
        w.RewriteWholeChain(1, p => p["passed"] = false);
        w.Verify(VerificationProfile.Checkpointed);
        Assert.Equal("INC_VERIFICATION_INSUFFICIENT", Refusal(() => log.RecordVerification(id, w.ReportsFolder, w.LedgerPath)));
        Assert.Equal(IncidentState.RecoveryAuthorised, log.Find(id)!.State);
    }

    [Fact]
    public async Task A_rejected_recovery_goes_back_to_review_and_every_approval_is_needed_again()
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");

        var i = w.Decide(log, id, ReviewAction.RejectRecovery, "bob");

        Assert.Equal(IncidentState.UnderReview, i.State);
        Assert.Empty(i.Approvals);
    }

    [Fact]
    public async Task Two_people_who_authorise_different_successors_have_not_agreed()
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice", successor: "ledger-2");

        Assert.Equal("INC_APPROVALS_DISAGREE", Refusal(() => w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob", successor: "ledger-3")));
    }

    // ---------- decisions that must not count ----------

    [Fact]
    public async Task A_decision_only_fits_the_exact_evidence_the_person_saw()
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        var seen = log.Find(id)!.EvidenceDigest;
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        log.AddEvidence(id, "forensic-copy", new string('a', 64));

        Assert.Empty(log.Find(id)!.Approvals); // new evidence: the first approval no longer fits
        Assert.Equal("INC_EVIDENCE_CHANGED", Refusal(() => w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob", digest: seen)));
    }

    [Fact]
    public async Task The_same_signed_decision_cannot_be_used_twice_or_for_another_incident()
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        var other = log.Report("SIG_INVALID", "independent-verifier", TrailWorld.LedgerId, "r");
        var i = log.Find(id)!;
        var decision = w.Key("alice").Sign(EvidenceContext.IncidentReview, new IncidentReviewRecord(i.LedgerId, id, ReviewAction.Acknowledge, i.EvidenceDigest, "alice.example", "TEST_REASON", null, DateTimeOffset.UtcNow).ToBody());
        log.Review(decision);

        Assert.Equal("INC_EVIDENCE_CHANGED", Refusal(() => log.Review(decision)));
        var moved = decision with { Body = new Dictionary<string, object?>(decision.Body) { ["incidentId"] = other } };
        Assert.Equal("SIG_INVALID", Refusal(() => log.Review(moved)));
        Assert.Equal(IncidentState.Open, log.Find(other)!.State);
    }

    [Theory]
    [InlineData("unregistered key", "SIG_KEY_UNKNOWN")]
    [InlineData("writer key", "SIG_SIGNER_NOT_AUTHORISED")]
    [InlineData("somebody else's name", "SIG_SIGNER_NOT_AUTHORISED")]
    [InlineData("not signed", "SIG_MISSING")]
    [InlineData("unknown action", "INC_DECISION_INVALID")]
    [InlineData("dated in the future", "INC_DECISION_TIME_INVALID")]
    [InlineData("dated before the incident", "INC_DECISION_TIME_INVALID")]
    [InlineData("retired key", "SIG_KEY_REVOKED_NO_ANCHOR")]
    public async Task Nobody_without_the_right_key_and_name_can_decide(string kind, string code)
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        if (kind == "retired key")
        {
            w.ChangeKey("alice", KeyState.Retired, DateTimeOffset.UtcNow);
        }

        Assert.Equal(code, Refusal(() =>
        {
            switch (kind)
            {
                case "unregistered key": w.Decide(log, id, ReviewAction.Acknowledge, "alice", key: "stranger"); break;
                case "writer key": w.Decide(log, id, ReviewAction.Acknowledge, "alice", key: "writer"); break;
                case "somebody else's name": w.Decide(log, id, ReviewAction.Acknowledge, "bob", key: "alice"); break;
                case "unknown action": w.Decide(log, id, "APPROVE_PURCHASE", "alice"); break;
                case "dated in the future": w.Decide(log, id, ReviewAction.Acknowledge, "alice", at: DateTimeOffset.UtcNow.AddHours(1)); break;
                case "dated before the incident": w.Decide(log, id, ReviewAction.Acknowledge, "alice", at: DateTimeOffset.UtcNow.AddHours(-1)); break;
                case "not signed":
                    var i = log.Find(id)!;
                    log.Review(EvidenceEnvelope.Unsigned(EvidenceContext.IncidentReview, new IncidentReviewRecord(i.LedgerId, id, ReviewAction.Acknowledge, i.EvidenceDigest, "alice.example", "TEST_REASON", null, DateTimeOffset.UtcNow).ToBody()));
                    break;
                default: w.Decide(log, id, ReviewAction.Acknowledge, "alice"); break;
            }
        }));
        Assert.Equal(IncidentState.Open, log.Find(id)!.State);
    }

    [Fact]
    public async Task Without_a_trusted_key_list_incidents_are_still_recorded_but_no_decision_counts()
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        File.Move(w.RegistryPath, w.RegistryPath + ".gone");

        Assert.Equal(IncidentState.Open, log.Find(id)!.State);
        Assert.Contains(log.Read().Problems, p => p.StartsWith("INC_REVIEW_NOT_COUNTED", StringComparison.Ordinal));
        log.Report("REG_UNAVAILABLE", "decision-register", null, "x");
        Assert.Equal(2, log.Read().Incidents.Count);
    }

    [Fact]
    public async Task When_a_reviewers_key_turns_out_to_be_stolen_their_decisions_stop_counting_and_the_incident_is_open_again()
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        Assert.Equal(IncidentState.RecoveryAuthorised, log.Find(id)!.State);

        w.ChangeKey("bob", KeyState.Compromised, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddDays(-1));

        var i = log.Find(id)!;
        Assert.Equal(IncidentState.UnderReview, i.State);
        Assert.Equal("alice.example", Assert.Single(i.Approvals).Reviewer);
    }

    [Theory]
    [InlineData("typed in")]
    [InlineData("line removed")]
    [InlineData("line changed")]
    public async Task An_incident_file_that_was_edited_by_hand_gives_nobody_a_decision(string kind)
    {
        var (w, log, id) = await OpenAsync();
        await using var _ = w;
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        var stored = EvidenceStore.ReadAll(w.IncidentsPath);
        var lines = File.ReadAllLines(w.IncidentsPath);
        if (kind == "typed in")
        {
            // A perfectly linked event with an unsigned "decision" in it.
            var i = log.Find(id)!;
            var fake = EvidenceEnvelope.Unsigned(EvidenceContext.IncidentReview, new IncidentReviewRecord(i.LedgerId, id, ReviewAction.AuthoriseRecovery, i.EvidenceDigest, "bob.example", "TEST_REASON", null, DateTimeOffset.UtcNow).ToBody());
            DurableFile.AppendLine(w.IncidentsPath, EvidenceEnvelope.Unsigned("vsl-gov/incident-event/v1", new Dictionary<string, object?>
            {
                ["type"] = "REVIEWED", ["incidentId"] = id, ["decision"] = fake.ToLine(), ["at"] = Times.Text(DateTimeOffset.UtcNow), ["previousDigest"] = stored[^1].Digest(),
            }).ToLine());
            Assert.Empty(log.Find(id)!.Approvals);
            Assert.Contains(log.Read().Problems, p => p.Contains("SIG_MISSING"));
            return;
        }

        File.WriteAllText(w.IncidentsPath, kind == "line removed" ? lines[1] + "\n" : lines[0].Replace("CHAIN_HASH_MISMATCH", "WRT_LOCK_TIMEOUT") + "\n" + lines[1] + "\n");

        Assert.Contains("INC_LOG_BROKEN", log.Read().Problems);
        Assert.Equal("INC_LOG_BROKEN", Refusal(() => log.Report("X", "y", null, "z"))); // never written over
    }

    [Fact]
    public async Task A_problem_that_comes_back_after_recovery_was_verified_opens_the_review_again()
    {
        var (w, log, id) = await OpenAsync("REG_UNAVAILABLE");
        await using var _ = w;
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        log.RecordOtherEvidence(id, "a screenshot or a log extract"u8.ToArray());

        log.Report("REG_UNAVAILABLE", "independent-verifier", TrailWorld.LedgerId, "again");

        var i = log.Find(id)!;
        Assert.Equal(IncidentState.UnderReview, i.State);
        Assert.Empty(i.Approvals);
    }

    [Fact]
    public async Task Many_incidents_reported_at_once_are_all_kept_in_one_unbroken_file()
    {
        var (w, _, _) = await OpenAsync();
        await using var __ = w;

        // Each writer waits up to 5 seconds for its turn, and every turn writes through to the disk. On a slow disk 40 writers need longer than that, and the last ones are told "busy".
        // Then nothing was stored (see the next test) and the writer tries again, as IncidentProblemSink does. What must never happen is a lost, doubled or damaged incident.
        await Task.WhenAll(Enumerable.Range(0, 40).Select(n => Task.Run(() =>
        {
            while (true)
            {
                try
                {
                    return w.Incidents().Report("CODE_" + n % 10, "component", null, "ref-" + n);
                }
                catch (TimeoutException)
                {
                }
            }
        }))).WaitAsync(TimeSpan.FromMinutes(2));

        var view = w.Incidents().Read();
        Assert.Empty(view.Problems);
        Assert.Equal(11, view.Incidents.Count);
        Assert.All(view.Incidents.Skip(1), i => Assert.Equal(4, i.Occurrences));
    }

    [Fact]
    public async Task A_busy_store_refuses_a_report_without_storing_any_of_it_so_trying_again_counts_it_once()
    {
        var (w, _, _) = await OpenAsync();
        await using var __ = w;
        var hurried = new IncidentLog(w.IncidentsPath, gateLimit: TimeSpan.FromMilliseconds(50));
        var before = Directory.GetFiles(Path.GetDirectoryName(w.IncidentsPath)!).Order(StringComparer.Ordinal).Select(f => (f, new FileInfo(f).Length)).ToList();
        var stored = File.ReadAllText(w.IncidentsPath);

        using (DurableFile.TakeGate(w.IncidentsPath + ".gate", TimeSpan.FromSeconds(5)))
        {
            Assert.Throws<TimeoutException>(() => hurried.Report("CODE_BUSY", "component", null, "ref-busy"));
        }

        Assert.Equal(stored, File.ReadAllText(w.IncidentsPath));
        Assert.Equal(before, Directory.GetFiles(Path.GetDirectoryName(w.IncidentsPath)!).Order(StringComparer.Ordinal).Select(f => (f, new FileInfo(f).Length)).ToList());

        hurried.Report("CODE_BUSY", "component", null, "ref-busy");

        var view = w.Incidents().Read();
        Assert.Empty(view.Problems);
        Assert.Equal(1, Assert.Single(view.Incidents, i => i.Code == "CODE_BUSY").Occurrences);
    }

    // ---------- the sink inside the application ----------

    [Fact]
    public async Task A_sink_that_cannot_write_loses_only_its_own_line_and_says_so()
    {
        await using var w = new TrailWorld();
        var errors = new List<string>();
        var sink = new IncidentProblemSink(new IncidentLog(Path.Combine(w.Folder, "no-such-folder", "x.jsonl")), null, errors.Add);

        var (status, _) = await w.DecideAsync(w.Writer(new LedgerWriterTests.Broken { Before = (_, _) => throw new IOException() }), sink: sink);
        await sink.DisposeAsync();

        Assert.Equal(AuditReasonCodes.LedgerAppendFailed, status.ReasonCode);
        Assert.NotEmpty(errors);
        Assert.Equal(1, sink.Lost);
    }

    [Fact]
    public async Task A_flood_of_the_same_problem_is_one_incident_with_the_right_count_and_few_lines()
    {
        await using var w = new TrailWorld();
        await using (var sink = new IncidentProblemSink(w.Incidents(), TrailWorld.LedgerId))
        {
            for (var i = 0; i < 200; i++)
            {
                sink.Report(new AuditProblem("WRT_QUARANTINED", "ledger-writer", "d" + i, DateTimeOffset.UtcNow));
            }
        }

        var incident = Assert.Single(w.Incidents().Read().Incidents);
        Assert.Equal(200, incident.Occurrences);
        Assert.True(File.ReadAllLines(w.IncidentsPath).Length <= 3);
    }

    // ---------- recovery from end to end ----------

    [Fact]
    public async Task A_damaged_ledger_is_replaced_by_a_successor_only_by_two_people_and_the_old_file_stays_untouched()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        var ids = await w.DecideManyAsync(2);
        w.WriteLines(w.Lines().Select((l, i) => i == 9 ? l.Replace("\"passed\": true", "\"passed\": false") : l));
        var damaged = w.LedgerBytes;
        await using var sink = new IncidentProblemSink(w.Incidents(), TrailWorld.LedgerId);
        var (status, lost) = await w.DecideAsync(w.Writer(), sink: sink);
        Assert.Equal(AuditReasonCodes.LedgerVerifyFailed, status.ReasonCode);
        await sink.DisposeAsync();
        var log = w.Incidents();
        var incident = Assert.Single(log.Read().Incidents);
        Assert.Equal((FailureClass.LedgerIntegrity, "WRT_VERIFY_FAILED"), (incident.Policy.Class, incident.Code));
        var ops = new AuditOperations();
        var newPath = Path.Combine(w.Folder, "ledger", "audit-2.jsonl");
        string Refused(Action a) => Assert.Throws<OperationRefusedException>(a).Code;

        Assert.Equal("OPS_RECOVERY_NOT_AUTHORISED", Refused(() => ops.StartSuccessor(w.Custody, log, incident.IncidentId, "test-ledger-2", newPath)));
        AuditOperations.LinkQuarantine(w.Custody, log, incident.IncidentId);
        w.Decide(log, incident.IncidentId, ReviewAction.Acknowledge, "alice");
        w.Decide(log, incident.IncidentId, ReviewAction.AuthoriseRecovery, "alice", successor: "test-ledger-2");
        Assert.Equal("OPS_RECOVERY_NOT_AUTHORISED", Refused(() => ops.StartSuccessor(w.Custody, log, incident.IncidentId, "test-ledger-2", newPath)));
        w.Decide(log, incident.IncidentId, ReviewAction.AuthoriseRecovery, "bob", successor: "test-ledger-2");
        Assert.Equal("OPS_LEDGER_NEEDS_SUCCESSOR", Refused(() => ops.LiftQuarantine(w.Custody, log, incident.IncidentId))); // damage can never be waved through
        Assert.Equal("OPS_SUCCESSOR_NOT_AUTHORISED", Refused(() => ops.StartSuccessor(w.Custody, log, incident.IncidentId, "test-ledger-7", newPath)));

        var identity = ops.StartSuccessor(w.Custody, log, incident.IncidentId, "test-ledger-2", newPath);

        Assert.Equal((TrailWorld.LedgerId, Hashing.Sha256Hex(damaged)), (identity.PredecessorLedgerId, identity.PredecessorSha256));
        Assert.Null(w.Custody.Quarantine());
        var writer = w.Writer(change: o => o.LedgerPath = newPath);
        var late = await ops.CompleteLateAsync(w.Register(), w.Register(), writer, TimeSpan.Zero);
        Assert.Equal((1, 1), (late.Attempted, late.Persisted));
        Assert.Equal(LedgerPersistenceStatus.Persisted, await w.StoredStatusAsync(lost));
        Assert.Equal(damaged, w.LedgerBytes); // the evidence of what went wrong is still exactly there
        var records = LedgerScan.Read(File.ReadAllBytes(newPath)).Records;
        Assert.Equal(7, records.Count);
        Assert.All(records, r => Assert.True(r.Flag("recordedLate")));

        // The verifier now looks at the successor. The decision that was complete in the old file is accounted for; the one whose record was changed is honestly still missing.
        var newCheckpoints = Path.Combine(w.Folder, "checkpoints", "checkpoints-2.jsonl");
        w.Custodian.Checkpoint("test-ledger-2", newPath, newCheckpoints, "c");
        await Task.Delay(20);
        await w.ExportAsync();
        VerificationRequest Successor(VerificationRequest r) => r with { LedgerId = "test-ledger-2", LedgerPath = newPath, CheckpointsPath = newCheckpoints, PredecessorPath = w.LedgerPath, PredecessorSha256 = identity.PredecessorSha256 };
        var full = w.Verify(VerificationProfile.Full, change: Successor);
        Assert.Equal(VerificationStatus.Incomplete, full.Overall);
        Assert.Equal(ids[1], Assert.Single(full.Findings, f => f.Code == "REC_DECISION_NOT_PERSISTED").Reference);
        Assert.False(full.BlocksAppend);
        w.Verify(VerificationProfile.Checkpointed, change: Successor);
        AuditOperations.RecordVerification(w.Custody, log, incident.IncidentId, w.ReportsFolder);
        Assert.Equal(IncidentState.Closed, w.Decide(log, incident.IncidentId, ReviewAction.Close, "alice").State);
        Assert.Contains("SUCCESSOR_AUTHORISED", File.ReadAllText(w.Custody.HistoryPath));
        Assert.Contains("QUARANTINE_LIFTED", File.ReadAllText(w.Custody.HistoryPath));
    }

    [Fact]
    public async Task A_sound_ledger_with_an_unexplained_record_can_be_released_after_two_people_decided()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        var (_, id) = await w.DecideAsync(writer: null);
        new SdkLedgerAppender().Append(w.LedgerPath, "x", id, new Dictionary<string, object?> { ["governanceDecisionId"] = id });
        await w.Writer().WriteAsync(RegisteredDecision.From(await w.Register().UpdateStatusAsync(id, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))!);
        Assert.False(w.Custody.Quarantine()!.LedgerDamaged);
        var log = w.Incidents();
        var incident = log.Report(AuditReasonCodes.LedgerDecisionConflict, "ledger-writer", TrailWorld.LedgerId, id);
        AuditOperations.LinkQuarantine(w.Custody, log, incident);
        w.Decide(log, incident, ReviewAction.Acknowledge, "alice");
        w.Decide(log, incident, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, incident, ReviewAction.AuthoriseRecovery, "bob");

        new AuditOperations().LiftQuarantine(w.Custody, log, incident);

        Assert.Equal(LedgerPersistenceStatus.Persisted, (await w.DecideAsync(w.Writer())).Status.Persistence);
    }

    [Fact]
    public async Task An_old_authorisation_does_not_lift_a_later_quarantine()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        var log = w.Incidents();
        var id = log.Report("WRT_VERIFY_FAILED", "ledger-writer", TrailWorld.LedgerId, "x");
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        await Task.Delay(20);
        w.Custody.PlaceQuarantine(new QuarantineRecord(TrailWorld.LedgerId, "NEW_PROBLEM", null, DateTimeOffset.UtcNow, 0, Hashing.Sha256Hex([]), false));

        Assert.Equal("OPS_RECOVERY_NOT_AUTHORISED", Assert.Throws<OperationRefusedException>(() => new AuditOperations().LiftQuarantine(w.Custody, log, id)).Code);
    }

    [Fact]
    public async Task A_verifier_report_becomes_one_incident_per_kind_of_error_and_importing_it_twice_adds_no_second_one()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(2);
        await w.WitnessAsync();
        w.RewriteWholeChain(4, p => p["passed"] = false);
        await w.ExportAsync();
        w.Verify(VerificationProfile.Full, authenticity: true);
        var log = w.Incidents();

        var ids = AuditOperations.ImportReport(log, w.ReportsFolder);
        var again = AuditOperations.ImportReport(log, w.ReportsFolder);

        Assert.Equal(ids, again);
        var incidents = log.Read().Incidents;
        Assert.Contains(incidents, i => i.Policy.Class == FailureClass.CheckpointIntegrity);
        Assert.Contains(incidents, i => i.Policy.Class == FailureClass.WriterAuthenticity);
        Assert.Contains(incidents, i => i.Policy.Class == FailureClass.AuditPersistence);
        Assert.All(incidents, i => Assert.Equal(Hashing.Sha256Hex(w.LatestReport), Assert.Single(i.Evidence)));
    }

    // ---------- the real programs, used by hand ----------

    [Fact]
    public async Task The_operator_programs_work_together_and_refuse_an_unsigned_way_out()
    {
        await using var w = new TrailWorld(initialise: false);
        var env = new Dictionary<string, string> { ["TRAIL_PASS"] = TrailWorld.Passphrase };
        var custody = Path.Combine(w.Folder, "custody");
        async Task Ok(string tool, params string[] a)
        {
            var (exit, output) = await TrailWorld.RunAsync(tool, env, a);
            Assert.True(exit == 0, $"{tool} {a[0]}: {exit} {output}");
        }

        await Ok("Procurement.AuditOps", "init-ledger", "--custody", custody, "--ledger", w.LedgerPath, "--ledger-id", TrailWorld.LedgerId);
        Assert.Equal(30, (await TrailWorld.RunAsync("Procurement.AuditOps", env, "init-ledger", "--custody", custody, "--ledger", w.LedgerPath + "2", "--ledger-id", "x")).Exit);
        await w.DecideManyAsync(1);
        var rootFile = Path.Combine(w.Folder, "keys", "root.key");
        var checkpointKey = Path.Combine(w.Folder, "keys", "c.key");
        await Ok("AuditLedger.Custodian", "new-key", "--out", rootFile, "--passphrase-env", "TRAIL_PASS");
        await Ok("AuditLedger.Custodian", "new-key", "--out", checkpointKey, "--passphrase-env", "TRAIL_PASS");
        var root = KeyIds.Of(AuditLedger.Signing.EvidenceSigner.ReadPublicKey(rootFile + ".pub"));
        await Ok("AuditLedger.Custodian", "register-key", "--registry", w.RegistryPath, "--root-key", rootFile, "--passphrase-env", "TRAIL_PASS", "--public", checkpointKey + ".pub", "--purpose", "CHECKPOINT", "--label", "custodian-1",
            "--owner-role", "custodian", "--ledger-id", TrailWorld.LedgerId, "--valid-days", "30");
        await Ok("AuditLedger.Custodian", "checkpoint", "--ledger-id", TrailWorld.LedgerId, "--ledger", w.LedgerPath, "--checkpoints", w.CheckpointsPath, "--label", "custodian-1", "--key", checkpointKey, "--passphrase-env", "TRAIL_PASS", "--registry", w.RegistryPath, "--root", root);
        await Ok("Procurement.AuditOps", "export-register", "--audit-db", w.DatabasePath, "--out", w.ExportPath);
        await Ok("AuditLedger.Verifier", "--ledger-id", TrailWorld.LedgerId, "--ledger", w.LedgerPath, "--profile", "FULL", "--reports", w.ReportsFolder, "--checkpoints", w.CheckpointsPath, "--register-export", w.ExportPath, "--grace-seconds", "0");
        await Ok("Procurement.AuditOps", "confirm-checkpoints", "--audit-db", w.DatabasePath, "--ledger-id", TrailWorld.LedgerId, "--ledger", w.LedgerPath, "--checkpoints", w.CheckpointsPath, "--reports", w.ReportsFolder);
        w.Custody.PlaceQuarantine(new QuarantineRecord(TrailWorld.LedgerId, "TEST", null, DateTimeOffset.UtcNow, 0, Hashing.Sha256Hex([]), false));
        var incident = new IncidentLog(w.IncidentsPath).Report("WRT_QUARANTINED", "ledger-writer", TrailWorld.LedgerId, "x");

        var (exit, output) = await TrailWorld.RunAsync("Procurement.AuditOps", env, "lift-quarantine", "--custody", custody, "--log", w.IncidentsPath, "--registry", w.RegistryPath, "--root", root, "--min-registry-version", "1", "--incident", incident);

        Assert.Equal(30, exit);
        Assert.Contains("OPS_RECOVERY_NOT_AUTHORISED", output);
        Assert.NotNull(w.Custody.Quarantine());
    }
}
