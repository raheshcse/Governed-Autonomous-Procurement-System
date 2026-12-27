using Microsoft.EntityFrameworkCore;
using System.Security.Cryptography;
using System.Text;
using AuditLedger.Custodian;
using AuditLedger.Format;
using AuditLedger.Signing;
using AuditLedger.Verifier;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;

namespace Procurement.AuditTrail.Tests;

/// <summary>
/// The second independent review (2026-12-26) attacked the fixes of the first one. Every attack that worked is repeated here and must fail now. N, R and C numbers are those of
/// the security review report.
/// </summary>
public class SecondSecurityReviewTests
{
    private const string L = TrailWorld.LedgerId;

    private static EvidenceEnvelope Signed(TrailWorld w, Incident i, string action, string who) => w.Key(who).Sign(EvidenceContext.IncidentReview,
        new IncidentReviewRecord(i.LedgerId, i.IncidentId, action, i.EvidenceDigest, who + ".example", "TEST_REASON", null, DateTimeOffset.UtcNow).ToBody());

    private static void TypeIn(TrailWorld w, Dictionary<string, object?> body, DateTimeOffset? at = null)
    {
        body["at"] = Times.Text(at ?? DateTimeOffset.UtcNow);
        body["previousDigest"] = EvidenceStore.ReadAll(w.IncidentsPath)[^1].Digest();
        DurableFile.AppendLine(w.IncidentsPath, EvidenceEnvelope.Unsigned("vsl-gov/incident-event/v1", body).ToLine());
    }

    private static Dictionary<string, object?> Reviewed(TrailWorld w, string id, EvidenceEnvelope d, bool nameTheKeyList = true) => new()
    {
        ["type"] = "REVIEWED", ["incidentId"] = id, ["decision"] = d.ToLine(), ["registryVersion"] = nameTheKeyList ? (long)w.Registry().Version : null, ["registryDigest"] = nameTheKeyList ? w.Registry().Digest : null,
    };

    private static void Quarantine(TrailWorld w, bool damaged = false) => w.Custody.PlaceQuarantine(new QuarantineRecord(L, "WRT_DUPLICATE_DECISION", null, DateTimeOffset.UtcNow, 0, Hashing.Sha256Hex([]), damaged));

    private static void Authorise(TrailWorld w, IncidentLog log, string id)
    {
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
    }

    private static async Task<TrailWorld> WorldAsync(int decisions = 1)
    {
        var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(decisions);
        return w;
    }

    private static void Forge(TrailWorld w, TimeSpan lastIsLater = default)
    {
        var lines = w.Lines().ToList();
        var previous = w.Scan().Tip!.EntryHash;
        long n = lines.Count;
        foreach (var line in w.Lines().TakeLast(7))
        {
            var m = StrictJson.ParseObject(Encoding.UTF8.GetBytes(line));
            ((Dictionary<string, object?>)m["payload"]!)["governanceDecisionId"] = "forged";
            (m["decision_id"], m["entry_id"], m["sequence"], m["timestamp"], m["prev_hash"]) = ("forged", Guid.NewGuid().ToString(), n++, (DateTimeOffset.UtcNow + (lines.Count % 7 == 6 ? lastIsLater : TimeSpan.Zero)).ToUnixTimeMilliseconds() / 1000.0, previous);
            m.Remove("entry_hash");
            previous = CanonicalJson.Hash(m);
            m["entry_hash"] = previous;
            lines.Add(CanonicalJson.Text(m));
        }

        w.WriteLines(lines);
    }

    private static string Refused(Action a) => Assert.Throws<OperationRefusedException>(a).Code;

    // ---------- N1 and N2: the step for half-written lines touches nothing else ----------

    [Theory]
    [InlineData("ledger")]
    [InlineData("quarantine")]
    [InlineData("tip")]
    [InlineData("identity")]
    [InlineData("report")]
    [InlineData("export")]
    [InlineData("key list")]
    [InlineData("empty start")]
    public async Task N1_No_other_file_can_be_shortened(string file)
    {
        await using var w = await WorldAsync();
        Quarantine(w, damaged: true);
        await w.WitnessAsync(signed: false);
        w.Verify(VerificationProfile.Checkpointed);
        await w.ExportAsync();
        var path = file switch
        {
            "ledger" => w.LedgerPath,
            "quarantine" => w.Custody.QuarantinePath,
            "tip" => w.Custody.TipPath,
            "identity" => w.Custody.IdentityPath,
            "report" => ReportChain.PathOf(w.ReportsFolder, 1),
            "export" => w.ExportPath,
            "key list" => w.RegistryPath,
            _ => w.CheckpointsPath,
        };
        if (file is "ledger" or "key list")
        {
            File.AppendAllText(path, "{\"half");
        }

        if (file == "empty start")
        {
            File.WriteAllText(path, "{\"half"); // not one complete line
        }

        var before = File.ReadAllBytes(path);

        var code = Refused(() => new AuditOperations().SetAsideTornLine(w.Incidents(), path));

        Assert.Equal(before, File.ReadAllBytes(path));
        if (file is "key list" or "empty start")
        {
            Assert.Equal("EVD_STORE_NOT_SOUND", code); // refused because this kind of file is not on the list, or has no complete line, and not by luck later on
        }
    }

    [Fact]
    public async Task N2_A_whole_statement_without_its_line_end_is_never_removed()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        File.WriteAllBytes(w.CheckpointsPath, File.ReadAllBytes(w.CheckpointsPath)[..^1]);
        var before = File.ReadAllBytes(w.CheckpointsPath);

        Assert.Equal("EVD_LAST_LINE_IS_WHOLE", Refused(() => new AuditOperations().SetAsideTornLine(w.Incidents(), w.CheckpointsPath)));

        Assert.Equal(before, File.ReadAllBytes(w.CheckpointsPath));
    }

    [Fact]
    public async Task N2_Without_a_note_in_the_incident_log_nothing_is_shortened_and_the_note_names_the_file()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        var log = w.Incidents();
        log.Report("A_B", "v", L, "x");
        File.AppendAllText(w.CheckpointsPath, "{\"x");
        var good = File.ReadAllBytes(w.IncidentsPath);
        var before = File.ReadAllBytes(w.CheckpointsPath);
        File.AppendAllText(w.IncidentsPath, "{\"x");

        Assert.ThrowsAny<Exception>(() => new AuditOperations().SetAsideTornLine(log, w.CheckpointsPath));
        Assert.Equal(before, File.ReadAllBytes(w.CheckpointsPath));

        File.WriteAllBytes(w.IncidentsPath, good);
        var id = new AuditOperations().SetAsideTornLine(log, w.CheckpointsPath);
        Assert.Equal("store-checkpoints.jsonl", log.Find(id)!.FirstReference);
        Assert.Equal(before[..^3], File.ReadAllBytes(w.CheckpointsPath));
    }

    [Fact]
    public async Task N2_A_store_whose_links_are_broken_is_not_shortened()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        File.WriteAllText(w.CheckpointsPath, File.ReadAllLines(w.CheckpointsPath)[1] + "\n{\"half");

        Assert.Equal("EVD_STORE_NOT_SOUND", Refused(() => new AuditOperations().SetAsideTornLine(w.Incidents(), w.CheckpointsPath)));
    }

    // ---------- N3 and R02: "still on its way" cannot be stretched ----------

    [Fact]
    public async Task N3_A_long_grace_does_not_make_an_unregistered_decision_acceptable()
    {
        await using var w = await WorldAsync();
        Forge(w);
        w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, "c");
        await w.ExportAsync(DateTimeOffset.UtcNow);
        var later = new Later(TimeSpan.FromMinutes(5));
        File.WriteAllText(w.ExportPath, (await AuditOperations.ExportAsync(w.Register(), later.GetUtcNow())).ToJson());

        var r = new VerificationRun(w.Request(VerificationProfile.Full) with { WriteGrace = TimeSpan.FromDays(3650) }, later).Execute();

        Assert.Contains(r.Findings, f => f.Code == "REC_UNREGISTERED_ENTRY");
        Assert.True(r.BlocksAppend);
        var (exit, _) = await TrailWorld.RunAsync("AuditLedger.Verifier", null, "--ledger-id", L, "--ledger", w.LedgerPath, "--profile", "FULL", "--reports", w.ReportsFolder, "--grace-seconds", "31536000");
        Assert.Equal(2, exit);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(100)] // the last forged record is dated "just now", the others are not
    public async Task N3_An_older_register_export_does_not_make_a_forged_decision_acceptable(int lastIsLaterSeconds)
    {
        await using var w = await WorldAsync();
        await Task.Delay(20);
        await w.ExportAsync(); // a true export, made before the forgery
        await Task.Delay(20);
        Forge(w, TimeSpan.FromSeconds(lastIsLaterSeconds));
        w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, "c");

        // A little later the export is still young enough to be accepted, but the unknown decision is too old to be "still on its way".
        var r = new VerificationRun(w.Request(VerificationProfile.Full) with { WriteGrace = TimeSpan.FromSeconds(30) }, new Later(TimeSpan.FromSeconds(100))).Execute();

        Assert.DoesNotContain(r.Findings, f => f.Code == "REC_EXPORT_STALE");
        Assert.Contains(r.Findings, f => f is { Code: "REC_ENTRY_NOT_IN_EXPORT", Reference: "forged" });
        Assert.Equal((VerificationStatus.Unverifiable, 0), (r.Overall, r.DecisionsInFlight));
        Assert.False(r.BlocksAppend); // it may also be a true decision made after the export: a new export decides

        File.WriteAllText(w.ExportPath, (await AuditOperations.ExportAsync(w.Register(), new Later(TimeSpan.FromMinutes(5)).GetUtcNow())).ToJson());
        r = new VerificationRun(w.Request(VerificationProfile.Full) with { WriteGrace = TimeSpan.FromSeconds(30) }, new Later(TimeSpan.FromMinutes(5))).Execute();
        Assert.Contains(r.Findings, f => f is { Code: "REC_UNREGISTERED_ENTRY", Reference: "forged" });
        Assert.True(r.BlocksAppend);
    }

    [Fact]
    public async Task N3_An_older_register_export_does_not_hide_a_lost_decision()
    {
        await using var w = await WorldAsync();
        w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, "c");
        var (_, lost) = await w.DecideAsync(writer: null); // registered, but it never reaches the ledger
        await w.ExportAsync();
        VerificationReport At(TimeSpan t) => new VerificationRun(w.Request(VerificationProfile.Full) with { WriteGrace = TimeSpan.FromSeconds(30) }, new Later(t)).Execute();

        Assert.Equal((VerificationStatus.Valid, 1), (At(TimeSpan.Zero).Overall, At(TimeSpan.Zero).DecisionsInFlight)); // a moment later it may still arrive

        var r = At(TimeSpan.FromSeconds(100));
        Assert.Contains(r.Findings, f => f.Code == "REC_DECISION_NOT_PERSISTED" && f.Reference == lost);
        Assert.Equal(VerificationStatus.Incomplete, r.Overall);
    }

    private sealed class Later(TimeSpan by) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow + by;
    }

    [Fact]
    public async Task N3_A_report_with_unchecked_decisions_says_so_and_proves_no_recovery()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        var log = w.Incidents();
        var id = log.Report("REC_UNREGISTERED_ENTRY", "v", L, "x");
        Authorise(w, log, id);
        await Task.Delay(20);
        await w.DecideAsync(writer: null); // registered, not yet in the ledger
        await w.ExportAsync();
        var r = w.Verify(VerificationProfile.Full, change: q => q with { WriteGrace = TimeSpan.FromSeconds(30) });
        Assert.Equal((VerificationStatus.Valid, 1), (r.Overall, r.DecisionsInFlight));
        Assert.Contains("DECISIONS_IN_FLIGHT", r.Qualifiers);
        Assert.Contains("WRITE_GRACE_SECONDS_30", r.Qualifiers);

        Assert.Equal("INC_VERIFICATION_INSUFFICIENT", Assert.Throws<IncidentRefusedException>(() => AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder)).Code);
    }

    [Fact]
    public async Task R02_A_register_row_dated_in_the_future_does_not_hide_a_lost_decision()
    {
        await using var w = await WorldAsync(2);
        w.WriteLines(w.Lines()[..7]);
        w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, "c");
        var e = await AuditOperations.ExportAsync(w.Register(), DateTimeOffset.UtcNow);
        File.WriteAllText(w.ExportPath, (e with { Decisions = [e.Decisions[0], e.Decisions[1] with { RecordedAt = DateTimeOffset.UtcNow.AddYears(50) }] }).ToJson());

        var r = w.Verify(VerificationProfile.Full);

        Assert.Contains(r.Findings, f => f.Code == "REC_REGISTER_TIME_IN_FUTURE");
        Assert.NotEqual(VerificationStatus.Valid, r.Overall);
    }

    // ---------- N4 to N7, R05, R14: incidents ----------

    [Fact]
    public async Task N4_A_good_report_about_a_copy_does_not_close_an_incident_about_the_real_ledger()
    {
        await using var w = await WorldAsync(2);
        await w.WitnessAsync(signed: false);
        var copy = Path.Combine(w.Folder, "db", "backup.jsonl");
        File.Copy(w.LedgerPath, copy);
        w.RewriteWholeChain(1, p => p["passed"] = false);
        w.Verify(VerificationProfile.Checkpointed);
        var log = w.Incidents();
        var id = AuditOperations.ImportReport(log, w.ReportsFolder)[0];
        Authorise(w, log, id);
        await Task.Delay(20);
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed, change: q => q with { LedgerPath = copy }).Overall);

        Assert.Equal("INC_REPORT_IS_ABOUT_ANOTHER_FILE", Assert.Throws<IncidentRefusedException>(() => AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder)).Code);
        var sameSize = File.ReadAllBytes(copy);
        sameSize[^20] ^= 1; // the same length, one byte different
        File.WriteAllBytes(w.LedgerPath, sameSize);
        Assert.Equal("INC_REPORT_IS_ABOUT_ANOTHER_FILE", Assert.Throws<IncidentRefusedException>(() => AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder)).Code);
        Assert.Equal(IncidentState.RecoveryAuthorised, log.Find(id)!.State);
        File.Copy(copy, w.LedgerPath, overwrite: true); // when the ledger in use really is what was checked, the report counts
        Assert.Equal(IncidentState.RecoveryVerified, AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder).State);
    }

    [Fact]
    public async Task N5_New_evidence_after_the_verification_starts_the_review_again_whoever_adds_it()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "v", L, "x");
        Authorise(w, log, id);
        await Task.Delay(20);
        w.Verify(VerificationProfile.Checkpointed);
        AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder);
        Quarantine(w, damaged: true);

        AuditOperations.LinkQuarantine(w.Custody, new IncidentLog(w.IncidentsPath), id); // a reader without the key list

        Assert.Equal((IncidentState.UnderReview, 0), (log.Find(id)!.State, log.Find(id)!.Approvals.Count));
        Assert.Throws<IncidentRefusedException>(() => w.Decide(log, id, ReviewAction.Close, "alice"));
    }

    [Fact]
    public async Task N6_R14_Approvals_by_a_retired_reviewer_open_nothing()
    {
        await using var w = await WorldAsync();
        Quarantine(w);
        await Task.Delay(20);
        var log = w.Incidents();
        var id = log.Report("WRT_DUPLICATE_DECISION", "v", L, "x");
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        await Task.Delay(20);
        var before = DateTimeOffset.UtcNow;
        await Task.Delay(20);
        w.ChangeKey("bob", KeyState.Retired, DateTimeOffset.UtcNow);
        TypeIn(w, Reviewed(w, id, Signed(w, log.Find(id)!, ReviewAction.AuthoriseRecovery, "bob")), before); // signed after he left, dated before

        Assert.False(log.ApproversAreActive(log.Find(id)!));
        Assert.Equal("OPS_RECOVERY_NOT_AUTHORISED", Refused(() => new AuditOperations().LiftQuarantine(w.Custody, log, id)));
        Assert.NotNull(w.Custody.Quarantine());
    }

    [Fact]
    public async Task N7_A_clock_that_jumped_forward_is_named_instead_of_losing_decisions_silently()
    {
        await using var w = await WorldAsync();
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "v", L, "x");
        new IncidentLog(w.IncidentsPath, w.Registry, new Later(TimeSpan.FromDays(60))).Report("REG_UNAVAILABLE", "v", L, "x");

        Assert.Equal("INC_CLOCK_BEHIND_LOG", Assert.Throws<IncidentRefusedException>(() => w.Decide(log, id, ReviewAction.Acknowledge, "alice")).Code);
        log.Report("CHAIN_HASH_MISMATCH", "v", L, "y"); // problems can still be reported
        Assert.Equal(2, log.Find(id)!.Occurrences);
    }

    [Fact]
    public async Task R05_A_decision_that_does_not_name_its_key_list_does_not_count()
    {
        await using var w = await WorldAsync();
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "v", L, "x");

        TypeIn(w, Reviewed(w, id, Signed(w, log.Find(id)!, ReviewAction.Acknowledge, "alice"), nameTheKeyList: false));

        Assert.Equal(IncidentState.Open, log.Find(id)!.State);
        Assert.Contains(log.Read().Problems, p => p.Contains("KEY_REGISTRY_ROLLBACK", StringComparison.Ordinal));
    }

    // ---------- N8 to N11: the writer ----------

    [Theory]
    [InlineData("copy missing")]
    [InlineData("newer report about another ledger")]
    public async Task N8_N9_A_blocking_report_cannot_be_hidden(string how)
    {
        await using var w = await WorldAsync(2);
        await w.WitnessAsync(signed: false);
        Forge(w);
        File.WriteAllText(w.ExportPath, (await AuditOperations.ExportAsync(w.Register(), DateTimeOffset.UtcNow.AddMinutes(3))).ToJson());
        var r = new VerificationRun(w.Request(VerificationProfile.Full), new Later(TimeSpan.FromMinutes(3))).Execute();
        ReportStore.Save(w.ReportsFolder, r);
        Assert.True(r.BlocksAppend);
        if (how == "copy missing")
        {
            File.Delete(ReportStore.LatestPath(w.ReportsFolder));
        }
        else
        {
            w.Verify(VerificationProfile.Local, change: q => q with { LedgerId = "another-ledger" });
        }

        var (status, _) = await w.DecideAsync(w.Writer(change: o => o.VerifierReportPath = ReportStore.LatestPath(w.ReportsFolder)));

        Assert.Equal(AuditReasonCodes.VerifierReportBlocks, status.ReasonCode);
    }

    [Fact]
    public async Task N10_A_refused_retry_does_not_turn_Partial_into_NotPersisted()
    {
        await using var w = await WorldAsync();
        var (first, id) = await w.DecideAsync(w.Writer(new LedgerWriterTests.Broken { At = 4, Before = (_, _) => throw new IOException("disk") }));
        Assert.Equal(LedgerPersistenceStatus.Partial, first.Persistence);
        Quarantine(w);

        await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);

        Assert.Equal(LedgerPersistenceStatus.Partial, await w.StoredStatusAsync(id));
    }

    [Fact]
    public async Task N11_Closing_the_writer_ends_a_warm_up()
    {
        await using var w = await WorldAsync();
        CatalogueGapTests.Grow(w, 5_000);
        var writer = w.Writer();
        writer.WarmUp();
        await Task.Delay(100);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        await writer.DisposeAsync();

        var stopped = clock.Elapsed;
        clock.Restart();
        Assert.True(new VerifiedLedger().Check(w.LedgerPath).IsClean);
        Assert.True(stopped < clock.Elapsed * 0.75, $"Closing took {stopped.TotalMilliseconds} ms, a complete check takes {clock.ElapsedMilliseconds} ms.");
    }

    // ---------- R10 to R12, R17: the verifier and custody ----------

    [Fact]
    public async Task R10_Removing_the_newest_report_together_with_the_copy_is_said()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        w.Verify(VerificationProfile.Checkpointed);
        w.Verify(VerificationProfile.Checkpointed);
        File.Delete(ReportChain.PathOf(w.ReportsFolder, 2));
        File.Delete(ReportChain.LatestPath(w.ReportsFolder));

        Assert.Contains("LATEST_REPORT_COPY_MISSING", w.Verify(VerificationProfile.Checkpointed).Qualifiers);
        Assert.DoesNotContain("LATEST_REPORT_COPY_MISSING", w.Verify(VerificationProfile.Checkpointed).Qualifiers);
    }

    [Fact]
    public async Task R11_A_decision_in_the_old_ledger_that_nobody_registered_is_named()
    {
        await using var w = await WorldAsync();
        Forge(w);
        var (old, bytes) = (w.LedgerPath + ".old", w.LedgerBytes);
        File.WriteAllBytes(old, bytes);
        File.WriteAllBytes(w.LedgerPath, []);
        w.Custody.SaveTip(new KnownTip(L, -1, Hashing.Genesis, 0));
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        await w.ExportAsync();

        var r = w.Verify(VerificationProfile.Full, change: q => q with { PredecessorPath = old, PredecessorSha256 = Hashing.Sha256Hex(bytes) });

        Assert.Contains(r.Findings, f => f is { Code: "REC_PREDECESSOR_INCONSISTENT", Reference: "forged" });
        Assert.Equal(VerificationStatus.Incomplete, r.Overall);
    }

    [Fact]
    public async Task R12_An_emptied_time_evidence_file_is_not_good_enough()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync();
        await w.ExportAsync();
        Assert.Equal(AuthenticityStatus.Partial, w.Verify(VerificationProfile.Full, authenticity: true).Authenticity);
        File.WriteAllText(w.AnchorsPath, "");

        var r = w.Verify(VerificationProfile.Full, authenticity: true);

        Assert.Equal(AuthenticityStatus.Unverifiable, r.Authenticity);
        Assert.NotEqual(VerificationStatus.Valid, r.Overall);
    }

    [Fact]
    public async Task R17_The_quarantine_of_a_missing_ledger_has_no_false_fingerprint()
    {
        await using var w = await WorldAsync();
        File.Delete(w.LedgerPath);
        await w.DecideAsync(w.Writer());

        Assert.Equal((LedgerCustody.NoFingerprint, 0L), (w.Custody.Quarantine()!.Sha256, w.Custody.Quarantine()!.SizeBytes));
    }

    // ---------- C1 and C2: keys ----------

    [Theory]
    [InlineData("1.3.132.0.10")] // secp256k1
    [InlineData("1.3.36.3.3.2.8.1.1.7")] // brainpoolP256r1
    public async Task C1_Another_curve_of_the_same_size_is_refused(string oid)
    {
        ECDsa key;
        try
        {
            key = ECDsa.Create(ECCurve.CreateFromValue(oid));
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or CryptographicException)
        {
            return; // this computer cannot even make such a key
        }

        await using var w = new TrailWorld();
        var spki = key.ExportSubjectPublicKeyInfo();
        Assert.Equal(256, key.KeySize);
        Assert.False(KeyIds.IsP256(spki));
        Assert.Throws<StrictFormatException>(() => w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), _ => [w.Describe("writer", KeyPurpose.WriterAttestation, "x") with { PublicKey = spki, KeyId = KeyIds.Of(spki) }]));
        Assert.True(KeyIds.IsP256(w.Key("writer").PublicKey));
        var envelope = new EvidenceEnvelope(EvidenceContext.Attestation, new Dictionary<string, object?> { ["ledgerId"] = L }, KeyIds.Of(spki), null);
        Assert.False((envelope with { Signature = Convert.ToBase64String(key.SignData(envelope.SignedBytes(), HashAlgorithmName.SHA256)) }).VerifiesUnder(spki));
        key.Dispose();
    }

    [Fact]
    public async Task C2_A_revoked_checkpoint_key_cannot_date_its_own_checkpoint_but_a_retired_one_keeps_its_old_ones()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync();
        await w.ExportAsync();
        await Task.Delay(20);
        w.ChangeKey("checkpoint", KeyState.Retired, DateTimeOffset.UtcNow);
        Assert.Equal(AuthenticityStatus.Partial, w.Verify(VerificationProfile.Full, authenticity: true, save: false).Authenticity);

        var since = w.Registry().Find(w.Key("checkpoint").KeyId)!.StateSince!.Value;
        w.ChangeKey("checkpoint", KeyState.Revoked, since);

        var r = w.Verify(VerificationProfile.Full, authenticity: true, save: false);
        Assert.Contains(r.Findings, f => f.Code == "SIG_KEY_REVOKED_NO_ANCHOR");
        Assert.NotEqual(AuthenticityStatus.Partial, r.Authenticity);
    }

    // ---------- third review ----------

    /// <summary>A stop because of a forged decision, made visible in a stored FULL report.</summary>
    private static async Task<GovernanceAuditLedgerWriter> StoppedWriterAsync(TrailWorld w)
    {
        await w.WitnessAsync(signed: false);
        Forge(w);
        File.WriteAllText(w.ExportPath, (await AuditOperations.ExportAsync(w.Register(), DateTimeOffset.UtcNow.AddMinutes(3))).ToJson());
        ReportStore.Save(w.ReportsFolder, new VerificationRun(w.Request(VerificationProfile.Full), new Later(TimeSpan.FromMinutes(3))).Execute());
        var writer = w.Writer(change: o => o.VerifierReportPath = ReportStore.LatestPath(w.ReportsFolder));
        Assert.Equal(AuditReasonCodes.VerifierReportBlocks, (await w.DecideAsync(writer)).Status.ReasonCode);
        return writer;
    }

    [Theory]
    [InlineData("LOCAL")]
    [InlineData("CHECKPOINTED")]
    [InlineData("FULL without its export")]
    [InlineData("FULL with an export that cannot tell")]
    [InlineData("reports removed")]
    public async Task T1_A_later_report_that_did_not_check_the_same_thing_does_not_release_the_writer(string later)
    {
        await using var w = await WorldAsync(2);
        await using var writer = await StoppedWriterAsync(w);
        switch (later)
        {
            case "LOCAL": Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Local).Overall); break;
            case "CHECKPOINTED": Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed).Overall); break;
            case "FULL without its export": Assert.False(w.Verify(VerificationProfile.Full, change: q => q with { RegisterExportPath = w.ExportPath + ".gone" }).BlocksAppend); break;
            case "FULL with an export that cannot tell":
                File.WriteAllText(w.ExportPath, (await AuditOperations.ExportAsync(w.Register(), DateTimeOffset.UtcNow.AddMinutes(-1))).ToJson());
                Assert.False(w.Verify(VerificationProfile.Full).BlocksAppend);
                break;
            default: Directory.GetFiles(w.ReportsFolder, "*.json").ToList().ForEach(File.Delete); break;
        }

        Assert.Equal(AuditReasonCodes.VerifierReportBlocks, (await w.DecideAsync(writer)).Status.ReasonCode);
        if (later != "reports removed")
        {
            await using var restarted = w.Writer(change: o => o.VerifierReportPath = ReportStore.LatestPath(w.ReportsFolder));
            Assert.Equal(AuditReasonCodes.VerifierReportBlocks, (await w.DecideAsync(restarted)).Status.ReasonCode);
        }
    }

    [Fact]
    public async Task T1_A_report_that_checked_the_same_thing_and_found_it_good_releases_the_writer()
    {
        await using var w = await WorldAsync(2);
        var good = w.LedgerBytes;
        await w.WitnessAsync(signed: false);
        var writer = await StoppedWriterAsync(w);
        await using var _ = writer;
        File.WriteAllBytes(w.LedgerPath, good);
        await using (var db = w.Contexts().CreateDbContext())
        {
            // The decision that was refused while the writer was stopped would, 4 minutes later, rightly count as missing. This test is about something else.
            await db.GovernanceDecisionRecords.Where(r => r.LatestPersistenceStatus != LedgerPersistenceStatus.Persisted).ExecuteDeleteAsync();
        }

        // The report that stopped the writer is dated 3 minutes ahead. Only a report that starts after it may release it (finding X1), so this one runs a minute later.
        File.WriteAllText(w.ExportPath, (await AuditOperations.ExportAsync(w.Register(), DateTimeOffset.UtcNow.AddMinutes(4))).ToJson());
        var watch = new ReportWatch();
        Assert.Equal("INCOMPLETE", watch.StopReason(ReportStore.LatestPath(w.ReportsFolder), L));

        ReportStore.Save(w.ReportsFolder, new VerificationRun(w.Request(VerificationProfile.Full) with { WriteGrace = TimeSpan.FromMinutes(1), CheckpointsPath = w.CheckpointsPath, ReportsFolder = null }, new Later(TimeSpan.FromMinutes(4))).Execute());

        Assert.Null(watch.StopReason(ReportStore.LatestPath(w.ReportsFolder), L));
        Assert.Null(new ReportWatch().StopReason(ReportStore.LatestPath(w.ReportsFolder), L));
    }

    [Fact]
    public async Task T2_A_report_about_the_first_part_of_a_damaged_ledger_proves_nothing()
    {
        await using var w = await WorldAsync(2);
        var lines = w.Lines();
        var part = Path.Combine(w.Folder, "db", "part.jsonl");
        File.WriteAllText(part, string.Concat(lines[..7].Select(l => l + "\n")));
        w.Custodian.Checkpoint(L, part, w.CheckpointsPath, "c");
        w.WriteLines(lines.Select((l, i) => i == 10 ? l.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2") : l));
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "v", L, "x");
        Authorise(w, log, id);
        await Task.Delay(20);
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed, change: q => q with { LedgerPath = part }).Overall);

        Assert.Equal("INC_REPORT_IS_ABOUT_ANOTHER_FILE", Assert.Throws<IncidentRefusedException>(() => AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder)).Code);
    }

    [Fact]
    public async Task T3_An_export_that_is_older_than_two_minutes_is_not_enough_and_its_age_is_in_the_report()
    {
        await using var w = await WorldAsync();
        w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, "c");
        await w.ExportAsync();
        VerificationReport At(int seconds) => new VerificationRun(w.Request(VerificationProfile.Full), new Later(TimeSpan.FromSeconds(seconds))).Execute();

        Assert.Equal(VerificationStatus.Valid, At(60).Overall);
        Assert.Contains(At(60).Qualifiers, q => q.StartsWith("REGISTER_EXPORT_AGE_SECONDS_6", StringComparison.Ordinal));
        Assert.Equal(VerificationStatus.Unverifiable, At(150).Overall);
    }

    /// <summary>Every call is one more minute later: a verifier that needs very long.</summary>
    private sealed class Slow(int fastCalls) : TimeProvider
    {
        private int _calls;

        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddSeconds(Math.Max(0, ++_calls - fastCalls) * 15);
    }

    [Fact]
    public async Task T4_A_slow_check_does_not_turn_honest_recent_decisions_into_errors()
    {
        await using var w = await WorldAsync();
        w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, "c");
        await w.ExportAsync();
        await w.DecideManyAsync(1); // written after the export, a moment before the check
        await w.DecideAsync(writer: null);

        var r = new VerificationRun(w.Request(VerificationProfile.Full) with { WriteGrace = TimeSpan.FromSeconds(30), MaxExportAge = TimeSpan.FromDays(1) }, new Slow(fastCalls: 6)).Execute();

        Assert.DoesNotContain(r.Findings, f => f.Code is "REC_ENTRY_NOT_IN_EXPORT" or "REC_DECISION_NOT_PERSISTED");
        Assert.True(r.DecisionsInFlight >= 1);
    }

    [Fact]
    public async Task T6_A_decision_written_after_the_export_is_no_contradiction()
    {
        await using var w = await WorldAsync();
        await w.DecideAsync(writer: null);
        var export = await AuditOperations.ExportAsync(w.Register(), DateTimeOffset.UtcNow.AddSeconds(-10)); // the row still says NotAttempted
        await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);
        File.WriteAllText(w.ExportPath, export.ToJson());
        w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, "c");

        Assert.DoesNotContain(w.Verify(VerificationProfile.Full).Findings.Where(f => f.Severity == FindingSeverity.Error && f.Code == "REC_STATUS_DISAGREEMENT"), f => f.Reference == export.Decisions[1].GovernanceDecisionId);
    }

    [Fact]
    public async Task T8_An_incident_about_a_ledger_that_was_never_used_can_be_finished()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        var log = w.Incidents();
        var id = log.Report("REC_UNREGISTERED_ENTRY", "v", L, "x");
        Authorise(w, log, id);
        await Task.Delay(20);
        await w.Register().ListAsync(CancellationToken.None);
        await w.ExportAsync();
        Directory.CreateDirectory(Path.GetDirectoryName(w.CheckpointsPath)!);
        File.WriteAllText(w.CheckpointsPath, "");
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Full).Overall);

        Assert.Equal(IncidentState.RecoveryVerified, AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder).State);
    }

    [Theory]
    [InlineData(-1, 2)]
    [InlineData(121, 2)]
    [InlineData(0, 0)]
    [InlineData(120, 0)]
    public async Task The_limits_of_the_grace_option_are_exact(int seconds, int exit)
    {
        await using var w = await WorldAsync();

        Assert.Equal(exit, (await TrailWorld.RunAsync("AuditLedger.Verifier", null, "--ledger-id", L, "--ledger", w.LedgerPath, "--profile", "LOCAL", "--reports", w.ReportsFolder, "--grace-seconds", seconds.ToString(System.Globalization.CultureInfo.InvariantCulture))).Exit);
    }

    [Fact]
    public async Task Small_checks_that_had_no_test()
    {
        await using var w = await WorldAsync();

        // 1. The grace is limited for missing attestations too.
        await w.WitnessAsync();
        await w.DecideManyAsync(1);
        await w.ExportAsync();
        w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, TrailWorld.CustodianLabel, w.Key("checkpoint"), w.Registry());
        File.WriteAllText(w.ExportPath, (await AuditOperations.ExportAsync(w.Register(), DateTimeOffset.UtcNow.AddMinutes(5))).ToJson());
        var r = new VerificationRun(w.Request(VerificationProfile.Full, authenticity: true) with { WriteGrace = TimeSpan.FromDays(9) }, new Later(TimeSpan.FromMinutes(5))).Execute();
        Assert.Contains(r.Findings, f => f.Code == "ATT_MISSING");

        // 2. A stop by hand on a ledger that is gone has no false fingerprint.
        File.Delete(w.LedgerPath);
        w.Custody.QuarantineByHand("OPERATOR_STOP", DateTimeOffset.UtcNow);
        Assert.Equal(LedgerCustody.NoFingerprint, w.Custody.Quarantine()!.Sha256);
    }

    [Fact]
    public async Task An_expired_reviewer_key_opens_nothing_and_a_decision_is_judged_at_the_time_its_event_will_carry()
    {
        await using var w = new TrailWorld();
        var end = DateTimeOffset.UtcNow.AddMinutes(2);
        w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), _ => [w.Describe("alice", KeyPurpose.IncidentReview, "alice.example", to: end), w.Describe("bob", KeyPurpose.IncidentReview, "bob.example")]);
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "v", L, "x");
        Authorise(w, log, id);
        Assert.True(log.ApproversAreActive(log.Find(id)!));
        Assert.False(new IncidentLog(w.IncidentsPath, w.Registry, new Later(TimeSpan.FromMinutes(3))).ApproversAreActive(log.Find(id)!));

        var other = log.Report("CHAIN_PREV_HASH_MISMATCH", "v", L, "x");
        new IncidentLog(w.IncidentsPath, w.Registry, new Later(TimeSpan.FromMinutes(4))).Report("REG_UNAVAILABLE", "v", L, "x"); // a clock four minutes ahead: within the tolerance, but after the key's end
        Assert.Equal("SIG_KEY_EXPIRED", Assert.Throws<IncidentRefusedException>(() => w.Decide(log, other, ReviewAction.Acknowledge, "alice")).Code);
    }

    [Fact]
    public async Task An_unconfirmed_decision_stays_unconfirmed_when_the_retry_is_refused()
    {
        await using var w = await WorldAsync();
        var (_, id) = await w.DecideAsync(writer: null);
        await w.Register().UpdateStatusAsync(id, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None);
        await w.Register().UpdateStatusAsync(id, LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed, CancellationToken.None);
        Quarantine(w);

        await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, await w.StoredStatusAsync(id));
    }

    [Fact]
    public async Task A_private_key_on_another_curve_is_not_loaded()
    {
        ECDsa key;
        try
        {
            key = ECDsa.Create(ECCurve.CreateFromValue("1.3.132.0.10"));
        }
        catch (Exception ex) when (ex is PlatformNotSupportedException or CryptographicException)
        {
            return; // this computer cannot even make such a key
        }

        await using var w = new TrailWorld();
        var path = Path.Combine(w.Folder, "other.key");
        File.WriteAllText(path, key.ExportEncryptedPkcs8PrivateKeyPem(TrailWorld.Passphrase, new PbeParameters(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 1000)));
        key.Dispose();

        Assert.Throws<CryptographicException>(() => EvidenceSigner.Load(path, TrailWorld.Passphrase));
    }

    [Fact]
    public async Task T9_A_whole_statement_with_a_wrong_last_byte_is_not_removed()
    {
        await using var w = await WorldAsync();
        await w.WitnessAsync(signed: false);
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        var bytes = File.ReadAllBytes(w.CheckpointsPath);
        bytes[^1] = (byte)'x';
        File.WriteAllBytes(w.CheckpointsPath, bytes);

        Assert.Equal("EVD_LAST_LINE_IS_WHOLE", Refused(() => new AuditOperations().SetAsideTornLine(w.Incidents(), w.CheckpointsPath)));
    }

    [Fact]
    public async Task T5_A_backup_of_the_same_ledger_cannot_explain_records_that_were_cut_off()
    {
        await using var w = await WorldAsync(2);
        var backup = Path.Combine(w.Folder, "db", "backup.jsonl");
        File.Copy(w.LedgerPath, backup);
        w.WriteLines(w.Lines()[..7]);
        w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, "c");
        await w.ExportAsync();

        var r = w.Verify(VerificationProfile.Full, change: q => q with { PredecessorPath = backup, PredecessorSha256 = Hashing.Sha256Hex(File.ReadAllBytes(backup)) });

        Assert.Equal(VerificationStatus.Incomplete, r.Overall);
        Assert.Contains(r.Findings, f => f.Code == "REC_PREDECESSOR_INCONSISTENT");
        Assert.Contains(r.Findings, f => f.Code == "REC_DECISION_NOT_PERSISTED");
    }

    [Fact]
    public async Task T1_Good_reports_that_disappear_stop_the_writer_too()
    {
        await using var w = await WorldAsync();
        w.Verify(VerificationProfile.Local);
        w.Verify(VerificationProfile.Local);
        var latest = ReportStore.LatestPath(w.ReportsFolder);
        var watch = new ReportWatch();
        Assert.Null(watch.StopReason(latest, L));

        File.Delete(ReportChain.PathOf(w.ReportsFolder, 2));
        Assert.Throws<IOException>(() => watch.StopReason(latest, L));
        File.Delete(ReportChain.PathOf(w.ReportsFolder, 1));
        Assert.Throws<IOException>(() => watch.StopReason(latest, L));
    }
}
