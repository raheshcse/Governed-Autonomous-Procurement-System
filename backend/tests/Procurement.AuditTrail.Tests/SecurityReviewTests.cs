using System.Text;
using System.Text.RegularExpressions;
using AuditLedger.Custodian;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;

namespace Procurement.AuditTrail.Tests;

/// <summary>
/// Every defect the independent security review proved with an attack, turned around: each test runs that attack and checks that it now fails. The numbers are those of the
/// review table in the Phase 7 report.
/// </summary>
public class SecurityReviewTests
{
    private static EvidenceEnvelope Signed(TrailWorld w, Incident i, string action, string who) => w.Key(who).Sign(EvidenceContext.IncidentReview,
        new IncidentReviewRecord(i.LedgerId, i.IncidentId, action, i.EvidenceDigest, who + ".example", "TEST_REASON", null, DateTimeOffset.UtcNow).ToBody());

    /// <summary>Adds a perfectly linked event to the incident file by hand, head file included: the strongest editor this design has to face.</summary>
    private static void TypeIn(TrailWorld w, Dictionary<string, object?> body, DateTimeOffset? at = null)
    {
        body["at"] = Times.Text(at ?? DateTimeOffset.UtcNow);
        body["previousDigest"] = EvidenceStore.ReadAll(w.IncidentsPath)[^1].Digest();
        DurableFile.AppendLine(w.IncidentsPath, EvidenceEnvelope.Unsigned("vsl-gov/incident-event/v1", body).ToLine());
    }

    private static Dictionary<string, object?> Reviewed(TrailWorld w, string id, EvidenceEnvelope decision) => new()
    {
        ["type"] = "REVIEWED", ["incidentId"] = id, ["decision"] = decision.ToLine(), ["registryVersion"] = (long)w.Registry().Version, ["registryDigest"] = w.Registry().Digest,
    };

    private static void Quarantine(TrailWorld w, string reason = "WRT_DUPLICATE_DECISION") => w.Custody.PlaceQuarantine(new QuarantineRecord(TrailWorld.LedgerId, reason, null, DateTimeOffset.UtcNow, 0, Hashing.Sha256Hex([]), false));

    private static void Authorise(TrailWorld w, IncidentLog log, string id, string? successor = null)
    {
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice", successor: successor);
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob", successor: successor);
    }

    private static async Task<TrailWorld> WorldAsync(int decisions = 1)
    {
        var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(decisions);
        return w;
    }

    [Fact]
    public async Task R01_One_signature_for_another_incident_typed_in_twice_is_not_two_people()
    {
        await using var w = await WorldAsync();
        var log = w.Incidents();
        var a = log.Report("REC_UNREGISTERED_ENTRY", "v", TrailWorld.LedgerId, "a");
        var b = log.Report("WRT_DUPLICATE_DECISION", "v", TrailWorld.LedgerId, "b");
        w.Decide(log, a, ReviewAction.Acknowledge, "alice");
        var one = Signed(w, log.Find(a)!, ReviewAction.AuthoriseRecovery, "alice");

        TypeIn(w, Reviewed(w, b, one));
        TypeIn(w, Reviewed(w, b, one));

        Assert.Equal(IncidentState.Open, log.Find(b)!.State);
        Assert.Empty(log.Find(b)!.Approvals);
        Assert.Contains(log.Read().Problems, p => p.Contains("INC_DECISION_FOR_ANOTHER_INCIDENT", StringComparison.Ordinal));
        Assert.Equal(1, IncidentLog.DifferentPeople([new("alice.example", "k1", default), new("ALICE.example", "k2", default)]));
        Assert.Equal(1, IncidentLog.DifferentPeople([new("alice.example", "k1", default), new("bob.example", "k1", default)]));
    }

    private static void Forge(TrailWorld w, double timestamp)
    {
        var lines = w.Lines().ToList();
        var previous = w.Scan().Tip!.EntryHash;
        long n = lines.Count;
        foreach (var line in w.Lines().TakeLast(7))
        {
            var m = StrictJson.ParseObject(Encoding.UTF8.GetBytes(line));
            ((Dictionary<string, object?>)m["payload"]!)["governanceDecisionId"] = "forged";
            (m["decision_id"], m["entry_id"], m["sequence"], m["timestamp"], m["prev_hash"]) = ("forged", Guid.NewGuid().ToString(), n++, timestamp, previous);
            m.Remove("entry_hash");
            previous = CanonicalJson.Hash(m);
            m["entry_hash"] = previous;
            lines.Add(CanonicalJson.Text(m));
        }

        w.WriteLines(lines);
    }

    [Theory]
    [InlineData(4e9)]
    [InlineData(1e300)]
    public async Task R02_A_forged_decision_dated_in_the_future_is_never_VALID(double timestamp)
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync();
        Forge(w, timestamp);
        await Task.Delay(20);
        await w.ExportAsync();

        var r = w.Verify(VerificationProfile.Full, authenticity: true);

        Assert.NotEqual(VerificationStatus.Valid, r.Overall);
        if (timestamp < 1e12)
        {
            Assert.Contains(r.Findings, f => f.Code == Codes.TimestampInFuture);
            Assert.Contains(r.Findings, f => f.Code == "REC_UNREGISTERED_ENTRY");
            Assert.True(r.BlocksAppend);
        }
    }

    [Fact]
    public async Task R02_An_old_register_export_cannot_excuse_unknown_records()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        await w.ExportAsync(DateTimeOffset.UtcNow.AddHours(-1));

        var r = w.Verify(VerificationProfile.Full);

        Assert.Contains(r.Findings, f => f.Code == "REC_EXPORT_STALE");
        Assert.NotEqual(VerificationStatus.Valid, r.Overall);
    }

    [Fact]
    public async Task R03_An_approved_incident_about_something_else_does_not_lift_a_quarantine()
    {
        await using var w = await WorldAsync();
        Quarantine(w);
        await Task.Delay(20);
        var log = w.Incidents();
        var id = log.Report("KEY_REGISTRY_ROLLBACK", "v", TrailWorld.LedgerId, "x");
        Authorise(w, log, id);

        Assert.Equal("OPS_RECOVERY_NOT_AUTHORISED", Assert.Throws<OperationRefusedException>(() => new AuditOperations().LiftQuarantine(w.Custody, log, id)).Code);
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        Assert.Empty(log.Find(id)!.Approvals); // naming the quarantine is new evidence: both people must decide again
    }

    [Fact]
    public async Task R04_A_report_written_by_hand_proves_nothing()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        w.Verify(VerificationProfile.Checkpointed);
        var fake = Directory.CreateDirectory(Path.Combine(w.Folder, "fake")).FullName;
        File.WriteAllText(ReportChain.PathOf(fake, 1), Encoding.UTF8.GetString(w.LatestReport).Replace("\"verifier\":\"AuditLedger.Verifier\",", ""));
        File.WriteAllText(ReportChain.PathOf(w.ReportsFolder, 2), Encoding.UTF8.GetString(w.LatestReport)); // a copy that is not linked to number 1

        foreach (var folder in new[] { fake, w.ReportsFolder })
        {
            await Assert.ThrowsAsync<OperationRefusedException>(() => AuditOperations.ConfirmCheckpointsAsync(w.Register(), TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, folder));
            Assert.Throws<OperationRefusedException>(() => AuditOperations.ImportReport(w.Incidents(), folder));
        }
    }

    [Fact]
    public async Task R05_An_older_key_list_that_hides_a_withdrawn_reviewer_is_refused()
    {
        await using var w = await WorldAsync();
        w.ChangeKey("bob", KeyState.Revoked, DateTimeOffset.UtcNow);
        var log = w.Incidents();
        var id = log.Report("WRT_DUPLICATE_DECISION", "v", TrailWorld.LedgerId, "x");
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        File.WriteAllLines(w.RegistryPath, File.ReadAllLines(w.RegistryPath)[..^1]);

        Assert.Equal(IncidentState.Open, log.Find(id)!.State); // decisions made under the newer list no longer fit
        Assert.Contains(log.Read().Problems, p => p.Contains("KEY_REGISTRY_ROLLBACK", StringComparison.Ordinal));
        Assert.Equal("KEY_REGISTRY_ROLLBACK", Assert.Throws<StrictFormatException>(() => KeyRegistry.Load(w.RegistryPath, w.Key("root").KeyId, minimumVersion: 2)).Code);
        Assert.Equal("KEY_TRUST_STALE", Assert.Throws<StrictFormatException>(() => KeyRegistry.Load(w.RegistryPath, w.Key("root").KeyId, maximumAge: TimeSpan.Zero)).Code);
    }

    [Fact]
    public async Task R06_A_problem_that_returns_after_closing_gets_a_new_incident_even_from_a_reader_without_the_key_list()
    {
        await using var w = await WorldAsync();
        var log = w.Incidents();
        var id = log.Report("REG_UNAVAILABLE", "decision-register", TrailWorld.LedgerId, "x");
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        log.RecordOtherEvidence(id, "x"u8.ToArray());
        w.Decide(log, id, ReviewAction.Close, "alice");

        var application = new IncidentLog(w.IncidentsPath); // as the API builds it
        var next = application.Report("REG_UNAVAILABLE", "decision-register", TrailWorld.LedgerId, "y");

        Assert.NotEqual(id, next);
        Assert.Equal(next, application.Report("REG_UNAVAILABLE", "decision-register", TrailWorld.LedgerId, "z"));
        Assert.Equal((IncidentState.Closed, IncidentState.Open, 2L), (log.Find(id)!.State, log.Find(next)!.State, log.Find(next)!.Occurrences));
    }

    [Fact]
    public async Task R07_Cutting_the_end_off_the_incident_file_is_noticed()
    {
        await using var w = await WorldAsync();
        var log = w.Incidents();
        var id = log.Report("WRT_DUPLICATE_DECISION", "v", TrailWorld.LedgerId, "x");
        Authorise(w, log, id);
        w.Decide(log, id, ReviewAction.RejectRecovery, "bob");
        File.WriteAllText(w.IncidentsPath, string.Concat(File.ReadAllLines(w.IncidentsPath)[..^1].Select(l => l + "\n")));

        Assert.Contains("INC_LOG_BROKEN", log.Read().Problems);
        Quarantine(w);
        Assert.Throws<IncidentRefusedException>(() => AuditOperations.LinkQuarantine(w.Custody, log, id));
        File.Delete(w.IncidentsPath);
        Assert.Contains("INC_LOG_BROKEN", log.Read().Problems); // deleting it completely is noticed too
    }

    [Fact]
    public async Task R08_Hostile_values_give_a_stored_report_and_never_a_crash()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        await w.ExportAsync();
        var checkpoint = EvidenceStore.ReadAll(w.CheckpointsPath)[0];
        var good = File.ReadAllBytes(w.CheckpointsPath);
        foreach (var (key, value) in new (string, object?)[] { ("checkpointTimestamp", null), ("checkpointTimestamp", "0001-01-01T00:00:00.0000000Z"), ("sequence", null), ("sequence", System.Numerics.BigInteger.Pow(10, 30)), ("entryHash", null), ("writerIdentity", 5L) })
        {
            File.WriteAllText(w.CheckpointsPath, EvidenceEnvelope.Unsigned(EvidenceContext.Checkpoint, new Dictionary<string, object?>(checkpoint.Body) { [key] = value }).ToLine() + "\n");
            Assert.NotEqual(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed).Overall);
        }

        File.WriteAllBytes(w.CheckpointsPath, good);
        var export = File.ReadAllText(w.ExportPath);
        foreach (var key in new[] { "exportedAt", "governanceDecisionId", "recordedAt", "persistenceStatus", "evaluationError" })
        {
            File.WriteAllText(w.ExportPath, Regex.Replace(export, $"\"{key}\":(\"[^\"]*\"|true|false)", $"\"{key}\":null"));
            Assert.Equal(VerificationStatus.Unavailable, w.Verify(VerificationProfile.Full, save: false).Overall);
        }

        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "v", TrailWorld.LedgerId, "x");
        TypeIn(w, new() { ["type"] = "REVIEWED", ["incidentId"] = id, ["decision"] = null });
        Assert.Contains("INC_LOG_BROKEN", log.Read().Problems);
    }

    [Fact]
    public async Task R08_An_unforeseen_failure_inside_a_run_is_itself_a_finding()
    {
        await using var w = await WorldAsync();
        await w.ExportAsync();

        var r = new VerificationRun(w.Request(VerificationProfile.Full) with { ClockTolerance = TimeSpan.MaxValue }).Execute(); // makes a date calculation inside the run overflow

        Assert.Equal(VerificationStatus.Unavailable, r.Overall);
        Assert.Contains(r.Findings, f => f.Code == "VER_RUN_FAILED");
    }

    [Fact]
    public async Task R09_A_worse_run_in_between_does_not_make_a_replaced_checkpoint_store_acceptable()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        w.Verify(VerificationProfile.Checkpointed);
        File.Delete(w.CheckpointsPath);
        w.Custodian.Checkpoint(TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, "attacker");
        File.Move(w.LedgerPath, w.LedgerPath + "x");
        Assert.Equal(VerificationStatus.Unavailable, w.Verify(VerificationProfile.Checkpointed).Overall);
        File.Move(w.LedgerPath + "x", w.LedgerPath);

        Assert.Equal(VerificationStatus.CheckpointMismatch, w.Verify(VerificationProfile.Checkpointed).Overall);
    }

    [Fact]
    public async Task R10_Deleting_the_newest_report_is_noticed_and_having_none_is_said()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        Assert.Contains("NO_EARLIER_REPORT", w.Verify(VerificationProfile.Checkpointed).Qualifiers);
        Assert.DoesNotContain("NO_EARLIER_REPORT", w.Verify(VerificationProfile.Checkpointed).Qualifiers);
        File.Delete(ReportChain.PathOf(w.ReportsFolder, 2));

        var r = w.Verify(VerificationProfile.Checkpointed);

        Assert.Contains(r.Findings, f => f.Code == "VER_REPORT_HISTORY_UNAVAILABLE");
        Assert.NotEqual(VerificationStatus.Valid, r.Overall);
    }

    [Fact]
    public async Task R11_Records_in_a_replaced_ledger_must_agree_with_the_register_too()
    {
        await using var w = await WorldAsync();
        w.RewriteWholeChain(6, p => { p["governanceOutcome"] = "Denied"; p["procurementApproved"] = true; });
        var (old, bytes) = (w.LedgerPath + ".old", w.LedgerBytes);
        File.WriteAllBytes(old, bytes);
        File.WriteAllBytes(w.LedgerPath, []);
        w.Custody.SaveTip(new KnownTip(TrailWorld.LedgerId, -1, Hashing.Genesis, 0));
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        await w.ExportAsync();

        var r = w.Verify(VerificationProfile.Full, change: q => q with { PredecessorPath = old, PredecessorSha256 = Hashing.Sha256Hex(bytes) });

        Assert.Equal(VerificationStatus.Incomplete, r.Overall);
        Assert.Contains(r.Findings, f => f.Code == "REC_PREDECESSOR_INCONSISTENT");
        Assert.False(r.BlocksAppend);
    }

    [Fact]
    public async Task R12_A_missing_anchor_file_is_an_outage_and_an_expired_key_counts_as_expired_without_one()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync();
        File.Delete(w.AnchorsPath);
        await w.ExportAsync();
        Assert.Equal(AuthenticityStatus.Unavailable, w.Verify(VerificationProfile.Full, authenticity: true).Authenticity);

        await using var x = new TrailWorld();
        x.Custodian.ChangeRegistry(x.RegistryPath, x.Key("root"), _ => [x.Describe("checkpoint", KeyPurpose.Checkpoint, TrailWorld.CustodianLabel), x.Describe("writer", KeyPurpose.WriterAttestation, TrailWorld.WriterLabel, to: DateTimeOffset.UtcNow.AddHours(-1))]);
        await x.DecideManyAsync(1);
        await x.ExportAsync();
        x.Custodian.Checkpoint(TrailWorld.LedgerId, x.LedgerPath, x.CheckpointsPath, TrailWorld.CustodianLabel, x.Key("checkpoint"), x.Registry());
        var records = x.Scan().Records;
        DurableFile.AppendLine(x.AttestationsPath, x.Key("writer").Sign(EvidenceContext.Attestation, new AttestationRecord(TrailWorld.LedgerId, records[0].DecisionId!, records.Select(q => ((long)q.Sequence, q.EntryHash)).ToList(), null, DateTimeOffset.UtcNow, TrailWorld.WriterLabel).ToBody()).ToLine());

        var r = x.Verify(VerificationProfile.Full, authenticity: true, change: q => q with { AttestationCheckpointsPath = null });

        Assert.Contains(r.Findings, f => f.Code == "SIG_KEY_EXPIRED");
        Assert.Equal(AuthenticityStatus.Unverifiable, r.Authenticity);
    }

    [Fact]
    public async Task R13_Withdrawing_a_retired_key_cannot_make_its_late_signatures_good()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        var now = DateTimeOffset.UtcNow;
        w.ChangeKey("writer", KeyState.Retired, now.AddHours(-3));

        Assert.Throws<StrictFormatException>(() => w.ChangeKey("writer", KeyState.Revoked, now));
        w.ChangeKey("writer", KeyState.Revoked, now.AddHours(-3));
        var late = w.Key("writer").Sign(EvidenceContext.Attestation, new Dictionary<string, object?> { ["ledgerId"] = TrailWorld.LedgerId });
        Assert.Equal("SIG_KEY_REVOKED_NO_ANCHOR", w.Registry().Judge(late, EvidenceContext.Attestation, TrailWorld.LedgerId, now.AddHours(-1), now));
    }

    [Fact]
    public async Task R14_A_withdrawn_reviewer_cannot_type_in_an_older_decision()
    {
        await using var w = await WorldAsync();
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "v", TrailWorld.LedgerId, "x");
        await Task.Delay(20);
        var before = DateTimeOffset.UtcNow;
        await Task.Delay(20);
        w.ChangeKey("bob", KeyState.Revoked, DateTimeOffset.UtcNow);
        var decision = Signed(w, log.Find(id)!, ReviewAction.Acknowledge, "bob");

        TypeIn(w, Reviewed(w, id, decision), before);

        Assert.Equal(IncidentState.Open, log.Find(id)!.State);
        TypeIn(w, new() { ["type"] = "OBSERVED", ["incidentId"] = id, ["reference"] = "x", ["occurrences"] = 1L }, before.AddHours(-1));
        Assert.Contains("INC_LOG_BROKEN", log.Read().Problems); // time never runs backwards in a true log
    }

    [Fact]
    public async Task R15_A_shortened_ledger_is_noticed_even_when_the_known_tip_file_is_gone()
    {
        await using var w = await WorldAsync(2);
        w.WriteLines(w.Lines()[..7]);
        File.Delete(w.Custody.TipPath);

        Assert.Equal(AuditReasonCodes.LedgerVerifyFailed, (await w.DecideAsync(w.Writer())).Status.ReasonCode);
        Assert.NotNull(w.Custody.Quarantine());
    }

    [Fact]
    public async Task R16_A_new_report_is_always_added_and_earlier_approvals_must_be_given_again()
    {
        await using var w = await WorldAsync(2);
        await w.WitnessAsync(signed: false);
        var log = w.Incidents();
        w.RewriteWholeChain(1, p => p["passed"] = false);
        w.Verify(VerificationProfile.Checkpointed);
        var id = AuditOperations.ImportReport(log, w.ReportsFolder)[0];
        Authorise(w, log, id);
        w.RewriteWholeChain(3, p => p["passed"] = false);
        w.Verify(VerificationProfile.Checkpointed);

        AuditOperations.ImportReport(log, w.ReportsFolder);

        var i = log.Find(id)!;
        Assert.Contains(Hashing.Sha256Hex(w.LatestReport), i.Evidence);
        Assert.Equal(IncidentState.UnderReview, i.State);
        Assert.Empty(i.Approvals);
    }

    [Fact]
    public async Task R17_A_ledger_that_was_gone_has_no_fingerprint_instead_of_a_false_one()
    {
        await using var w = await WorldAsync();
        Quarantine(w);
        File.Delete(w.LedgerPath);
        var log = w.Incidents();
        var id = log.Report("WRT_LEDGER_ABSENT", "v", TrailWorld.LedgerId, "x");
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        Authorise(w, log, id, successor: "L2");

        var identity = new AuditOperations().StartSuccessor(w.Custody, log, id, "L2", Path.Combine(w.Folder, "ledger", "b.jsonl"));

        Assert.Equal((null, "Absent"), (identity.PredecessorSha256, identity.PredecessorState));
    }

    [Fact]
    public async Task R18_One_key_cannot_be_registered_twice_under_two_ids()
    {
        await using var w = new TrailWorld();
        byte[] padded = [.. w.Key("alice").PublicKey, 0];

        Assert.Throws<StrictFormatException>(() => w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), _ =>
            [w.Describe("alice", KeyPurpose.IncidentReview, "alice.example"), w.Describe("alice", KeyPurpose.IncidentReview, "carol.example") with { PublicKey = padded, KeyId = KeyIds.Of(padded) }]));
    }

    [Fact]
    public async Task R19_Reports_may_not_be_stored_beside_the_ledger_however_the_folder_is_written()
    {
        await using var w = await WorldAsync();
        var folder = Path.GetDirectoryName(w.LedgerPath)!;

        var (exit, _) = await TrailWorld.RunAsync("AuditLedger.Verifier", null, "--ledger-id", TrailWorld.LedgerId, "--ledger", w.LedgerPath, "--profile", "LOCAL", "--reports", folder + Path.DirectorySeparatorChar);

        Assert.Equal(2, exit);
        Assert.Empty(Directory.GetFiles(folder, "report-*"));
    }

    [Theory]
    [InlineData("abbott.example", true)]
    [InlineData("llm-reviewer", false)]
    [InlineData("AI.reviewer", false)]
    public async Task The_word_list_for_reviewer_names_looks_at_whole_words(string label, bool accepted)
    {
        await using var w = new TrailWorld();
        void Register() => w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), _ => [w.Describe("alice", KeyPurpose.IncidentReview, label)]);
        if (accepted)
        {
            Register();
        }
        else
        {
            Assert.Throws<CustodianException>(Register);
        }
    }
}
