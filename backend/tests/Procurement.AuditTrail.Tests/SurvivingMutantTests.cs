using AuditLedger.Custodian;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;

namespace Procurement.AuditTrail.Tests;

/// <summary>Checks that could be removed from the code without any test noticing (found by mutation testing in the reliability review). Each now has its own test.</summary>
public class SurvivingMutantTests
{
    /// <summary>Writes with the real SDK, but changes what is written or what is answered.</summary>
    private sealed class Dishonest : ILedgerAppender
    {
        private readonly SdkLedgerAppender _real = new();

        public Func<IReadOnlyDictionary<string, object?>, IReadOnlyDictionary<string, object?>> Payload { get; init; } = p => p;

        public Func<string, string> DecisionId { get; init; } = d => d;

        public Func<string, string> Answer { get; init; } = a => a;

        public string Append(string ledgerPath, string identityLabel, string decisionId, IReadOnlyDictionary<string, object?> payload) => Answer(_real.Append(ledgerPath, identityLabel, DecisionId(decisionId), Payload(payload)));
    }

    public static TheoryData<string> Lies => ["payload", "decision id", "entry id"];

    [Theory]
    [MemberData(nameof(Lies))]
    public async Task A_sound_line_that_is_not_the_line_we_asked_for_is_never_accepted(string lie)
    {
        await using var w = new TrailWorld();
        var appender = lie switch
        {
            "payload" => new Dishonest { Payload = p => new Dictionary<string, object?>(p) { ["passed"] = false } },
            "decision id" => new Dishonest { DecisionId = _ => Guid.NewGuid().ToString("D") },
            _ => new Dishonest { Answer = _ => Guid.NewGuid().ToString("D") },
        };

        var (status, _) = await w.DecideAsync(w.Writer(appender));

        Assert.True(w.Scan().IsClean);
        Assert.Equal((LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed), (status.Persistence, status.ReasonCode));
        Assert.Single(w.Scan().Records);
        Assert.NotNull(w.Custody.Quarantine());
    }

    [Fact]
    public async Task A_quarantine_placed_while_the_writer_waits_for_its_turn_is_respected()
    {
        await using var w = new TrailWorld();
        var gate = DurableFile.TakeGate(w.Custody.GatePath, TimeSpan.Zero)!;
        var running = w.DecideAsync(w.Writer(), total: TimeSpan.FromSeconds(20));
        await Task.Delay(1500);
        w.Custody.PlaceQuarantine(new QuarantineRecord(TrailWorld.LedgerId, "X", null, DateTimeOffset.UtcNow, 0, Hashing.Sha256Hex([]), false));
        gate.Dispose();

        Assert.Equal(AuditReasonCodes.LedgerQuarantined, (await running).Status.ReasonCode);
        Assert.Empty(w.LedgerBytes);
    }

    [Fact]
    public async Task When_the_time_ends_between_two_appends_the_answer_is_Partial_and_the_rest_is_completed_later()
    {
        await using var w = new TrailWorld();
        var slow = new LedgerWriterTests.Broken { At = 3, After = _ => Thread.Sleep(5200) };

        var (status, id) = await w.DecideAsync(w.Writer(slow, o => o.AttemptLimit = TimeSpan.FromSeconds(5)), total: TimeSpan.FromSeconds(30));

        Assert.Equal(LedgerPersistenceStatus.Partial, status.Persistence);
        Assert.Equal(3, w.Scan().Records.Count);
        await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);
        Assert.Equal(LedgerPersistenceStatus.Persisted, await w.StoredStatusAsync(id));
        Assert.Equal(7, w.Scan().Records.Count);
    }

    private sealed class ChangedRow(IGovernanceDecisionRegister inner) : IGovernanceDecisionRegister
    {
        public Task<RegisterResult> RecordAsync(GovernanceDecisionRecord r, CancellationToken ct) => inner.RecordAsync(r, ct);

        public Task<RegisterResult> UpdateStatusAsync(string id, LedgerPersistenceStatus expected, LedgerPersistenceStatus next, string? reason, CancellationToken ct) => inner.UpdateStatusAsync(id, expected, next, reason, ct);

        public async Task<GovernanceDecisionRecord?> FindAsync(string id, CancellationToken ct)
        {
            var row = await inner.FindAsync(id, ct);
            typeof(GovernanceDecisionRecord).GetProperty(nameof(GovernanceDecisionRecord.RunId))!.SetValue(row, "another-run"); // this copy only; nothing is saved
            return row;
        }
    }

    [Fact]
    public async Task A_row_whose_content_changed_while_the_write_was_waiting_is_not_written()
    {
        await using var w = new TrailWorld();
        await using var writer = new GovernanceAuditLedgerWriter(w.Options(), new ChangedRow(w.Register()));

        Assert.Equal(AuditReasonCodes.RegisterStateForbids, (await w.DecideAsync(writer)).Status.ReasonCode);
        Assert.Empty(w.LedgerBytes);
    }

    [Fact]
    public async Task A_known_tip_that_belongs_to_another_ledger_stops_writing()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        w.Custody.SaveTip(w.Custody.Tip()! with { LedgerId = "another-ledger" });

        Assert.Equal(AuditReasonCodes.LedgerVerifyFailed, (await w.DecideAsync(w.Writer())).Status.ReasonCode);
        Assert.NotNull(w.Custody.Quarantine());
    }

    /// <summary>One decision that is half written, with its first record in the ledger twice, and one healthy decision behind it.</summary>
    private static async Task<(string Bad, string Good)> DuplicateAsync(TrailWorld w)
    {
        var (_, bad) = await w.DecideAsync(w.Writer(new LedgerWriterTests.Broken { At = 2, Before = (_, _) => throw new IOException("disk") }));
        new SdkLedgerAppender().Append(w.LedgerPath, TrailWorld.WriterLabel, bad, w.Scan().Records[0].Payload);
        var (_, good) = await w.DecideAsync(writer: null);
        return (bad, good);
    }

    [Fact]
    public async Task The_same_record_twice_is_refused_and_after_the_lift_it_no_longer_blocks_the_others()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        var (bad, good) = await DuplicateAsync(w);
        var operations = new AuditOperations();

        var first = await operations.CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);

        Assert.Equal((bad, AuditReasonCodes.DuplicateDecision), (first.Results[0].DecisionId, first.Results[0].Reason));
        Assert.NotNull(w.Custody.Quarantine());
        var log = w.Incidents();
        var id = log.Report("WRT_DUPLICATE_DECISION", "test", TrailWorld.LedgerId, bad);
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        await Task.Delay(5);
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        operations.LiftQuarantine(w.Custody, log, id);

        await operations.CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);

        Assert.Null(w.Custody.Quarantine());
        Assert.Equal(LedgerPersistenceStatus.Persisted, await w.StoredStatusAsync(good));
        Assert.NotEqual(LedgerPersistenceStatus.Persisted, await w.StoredStatusAsync(bad)); // it is not hidden: the register and the verifier still show it
        await operations.CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero, retryConflicts: true);
        Assert.NotNull(w.Custody.Quarantine());
    }

    [Fact]
    public async Task Closing_the_writer_refuses_what_is_still_queued()
    {
        await using var w = new TrailWorld();
        var firstId = (await w.DecideAsync(writer: null)).Id;
        var secondId = (await w.DecideAsync(writer: null)).Id;
        var first = RegisteredDecision.From(await w.Register().UpdateStatusAsync(firstId, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))!;
        var second = RegisteredDecision.From(await w.Register().UpdateStatusAsync(secondId, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))!;
        var appendEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var continueAppend = new ManualResetEventSlim();
        var writer = w.Writer(new LedgerWriterTests.Broken
        {
            After = _ =>
            {
                appendEntered.TrySetResult();
                continueAppend.Wait();
            },
        });

        try
        {
            var firstWrite = writer.WriteAsync(first);
            await appendEntered.Task;

            // WriteAsync enqueues synchronously while the first append is held by the signal above.
            var queuedWrite = writer.WriteAsync(second);
            var closing = writer.DisposeAsync().AsTask();
            continueAppend.Set();
            await closing;

            Assert.Equal(LedgerPersistenceStatus.Persisted, (await firstWrite).Status);
            Assert.Equal((LedgerPersistenceStatus.NotPersisted, AuditReasonCodes.WriterBusy), ((await queuedWrite).Status, (await queuedWrite).ReasonCode));
        }
        finally
        {
            continueAppend.Set();
        }

        Assert.Equal(7, w.Scan().Records.Count);
    }

    [Fact]
    public async Task The_custodian_signs_nothing_on_a_damaged_ledger_and_no_entry_of_another_writer()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideAsync(w.Writer(change: o => o.IdentityLabel = "somebody-else"));
        await w.ExportAsync();
        int Attest() => w.Custodian.Attest(TrailWorld.LedgerId, w.LedgerPath, w.AttestationsPath, RegisterExport.Parse(File.ReadAllBytes(w.ExportPath)), TrailWorld.WriterLabel, w.Key("writer"), w.Registry());

        Assert.Equal(0, Attest());
        w.WriteLines(w.Lines().Select((l, i) => i == 2 ? l.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2") : l));
        Assert.Equal("ATT_LEDGER_NOT_SOUND", Assert.Throws<CustodianException>(() => Attest()).Message);
        Assert.False(File.Exists(w.AttestationsPath) && new FileInfo(w.AttestationsPath).Length > 0);
    }

    [Fact]
    public async Task One_checkpoint_file_serves_one_ledger_only()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        var before = File.ReadAllBytes(w.CheckpointsPath);

        Assert.Equal("CKPT_LEDGER_ID_MISMATCH", Assert.Throws<CustodianException>(() => w.Custodian.Checkpoint("another-ledger", w.LedgerPath, w.CheckpointsPath, "c")).Message);
        Assert.Equal(before, File.ReadAllBytes(w.CheckpointsPath));
    }

    [Theory]
    [InlineData(KeyState.Retired, null)] // back to a milder state
    [InlineData(KeyState.Compromised, -30)] // the theft is said to have happened later
    [InlineData(KeyState.Compromised, null)] // the time of the theft disappears
    public async Task Each_key_history_rule_holds_by_itself(KeyState state, int? windowMinutes)
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        var now = DateTimeOffset.UtcNow;
        w.ChangeKey("writer", KeyState.Compromised, now, now.AddHours(-1));

        Assert.ThrowsAny<Exception>(() => w.ChangeKey("writer", state, now, windowMinutes is { } m ? now.AddMinutes(m) : state == KeyState.Retired ? now.AddHours(-1) : null));
        w.ChangeKey("writer", KeyState.Compromised, now, now.AddHours(-2)); // earlier is always allowed
    }

    private sealed class SlowClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddDays(-2);
    }

    [Fact]
    public async Task A_new_key_list_may_not_be_dated_before_the_one_it_replaces()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();

        Assert.Throws<StrictFormatException>(() => new CustodianService(new SlowClock()).ChangeRegistry(w.RegistryPath, w.Key("root"), k => k));
        Assert.Equal(1, w.Registry().Version);
    }

    [Fact]
    public async Task After_a_successor_the_incident_can_be_closed_although_the_lost_records_stay_visible()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(1);
        w.WriteLines(w.Lines().Take(6).Append("{}"));
        w.Custody.QuarantineByHand("OPERATOR_STOP", DateTimeOffset.UtcNow);
        var log = w.Incidents();
        var id = log.Report("WRT_QUARANTINED", "test", TrailWorld.LedgerId, "x");
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        await Task.Delay(5);
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice", successor: "L2");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob", successor: "L2");
        var next = Path.Combine(w.Folder, "ledger", "second.jsonl");
        new AuditOperations().StartSuccessor(w.Custody, log, id, "L2", next);
        await w.DecideAsync(w.Writer(change: o => o.LedgerPath = next));
        var checkpoints = w.CheckpointsPath + ".L2";
        w.Custodian.Checkpoint("L2", next, checkpoints, TrailWorld.CustodianLabel);

        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed, change: q => q with { LedgerId = "L2", LedgerPath = next, CheckpointsPath = checkpoints }).Overall);
        Assert.Equal(IncidentState.RecoveryVerified, AuditOperations.RecordVerification(w.Custody, log, id, w.ReportsFolder).State);
        Assert.Equal(IncidentState.Closed, w.Decide(log, id, ReviewAction.Close, "alice").State);
    }

    // ---------- found by the second mutation run ----------

    private static string Refusal(Action a) => Record.Exception(a) switch
    {
        IncidentRefusedException e => e.Code,
        OperationRefusedException e => e.Code,
        var other => throw new Xunit.Sdk.XunitException("No refusal but: " + other),
    };

    private static void Authorise(TrailWorld w, IncidentLog log, string id, bool second = true)
    {
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        if (second)
        {
            w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        }
    }

    [Fact]
    public async Task One_person_with_two_keys_is_still_one_person()
    {
        await using var w = new TrailWorld();
        w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), _ => [w.Describe("alice", KeyPurpose.IncidentReview, "alice.example"), w.Describe("bob", KeyPurpose.IncidentReview, "alice.example")]);
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "v", TrailWorld.LedgerId, "x");
        Authorise(w, log, id, second: false);
        var i = log.Find(id)!;
        var again = w.Key("bob").Sign(EvidenceContext.IncidentReview, new IncidentReviewRecord(i.LedgerId, id, ReviewAction.AuthoriseRecovery, i.EvidenceDigest, "alice.example", "TEST_REASON", null, DateTimeOffset.UtcNow).ToBody());

        Refusal(() => log.Review(again));

        Assert.Equal(IncidentState.UnderReview, log.Find(id)!.State);
    }

    [Theory]
    [InlineData("CHAIN_HASH_MISMATCH", "report about another ledger")]
    [InlineData("SIG_VERIFICATION_FAILED", "authenticity not checked")]
    [InlineData("REC_UNREGISTERED_ENTRY", "register not checked")]
    public async Task A_good_report_that_did_not_check_the_right_thing_proves_no_recovery(string code, string why)
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        var log = w.Incidents();
        var id = log.Report(code, "v", TrailWorld.LedgerId, "x");
        Authorise(w, log, id);
        var checkpoints = w.CheckpointsPath;
        var ledger = TrailWorld.LedgerId;
        if (why == "report about another ledger")
        {
            (ledger, checkpoints) = ("another-ledger", w.CheckpointsPath + ".other");
            w.Custodian.Checkpoint(ledger, w.LedgerPath, checkpoints, TrailWorld.CustodianLabel);
        }

        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed, change: q => q with { LedgerId = ledger, CheckpointsPath = checkpoints }).Overall);

        Assert.Equal("INC_VERIFICATION_INSUFFICIENT", Refusal(() => log.RecordVerification(id, w.ReportsFolder, w.LedgerPath)));
    }

    [Theory]
    [InlineData("one approval", "OPS_RECOVERY_NOT_AUTHORISED")]
    [InlineData("incident of another ledger", "OPS_RECOVERY_NOT_AUTHORISED")]
    [InlineData("incident log not intact", "OPS_RECOVERY_NOT_AUTHORISED")]
    [InlineData("ledger damaged since", "OPS_LEDGER_NEEDS_SUCCESSOR")]
    [InlineData("ledger cut since", "OPS_LEDGER_NEEDS_SUCCESSOR")]
    [InlineData("was damaged, now looks good", "OPS_LEDGER_NEEDS_SUCCESSOR")]
    [InlineData("nothing", null)]
    public async Task Each_condition_for_lifting_a_quarantine_holds_by_itself(string wrong, string? refusal)
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(2);
        w.Custody.PlaceQuarantine(new QuarantineRecord(TrailWorld.LedgerId, "X", null, DateTimeOffset.UtcNow, 0, Hashing.Sha256Hex([]), wrong.StartsWith("was damaged", StringComparison.Ordinal)));
        await Task.Delay(5);
        var log = w.Incidents();
        var id = log.Report(wrong == "one approval" ? "WRT_APPEND_UNCONFIRMED" : "WRT_DUPLICATE_DECISION", "test", wrong == "incident of another ledger" ? "another-ledger" : TrailWorld.LedgerId, "x");
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        Authorise(w, log, id, second: wrong != "one approval");
        Assert.Equal(IncidentState.RecoveryAuthorised, log.Find(id)!.State);
        switch (wrong)
        {
            case "incident log not intact": File.Delete(w.IncidentsPath + ".head"); break;
            case "ledger damaged since": w.WriteLines(w.Lines().Select((l, i) => i == 2 ? l.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2") : l)); break;
            case "ledger cut since": w.WriteLines(w.Lines()[..7]); break;
        }

        void Lift() => new AuditOperations().LiftQuarantine(w.Custody, log, id);
        if (refusal is null)
        {
            Lift();
            Assert.Null(w.Custody.Quarantine());
        }
        else
        {
            Assert.Equal(refusal, Refusal(Lift));
            Assert.NotNull(w.Custody.Quarantine());
        }
    }

    [Fact]
    public async Task A_report_made_before_the_newest_checkpoint_confirms_nothing()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        w.Verify(VerificationProfile.Checkpointed);
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);

        var e = await Assert.ThrowsAsync<OperationRefusedException>(() => AuditOperations.ConfirmCheckpointsAsync(w.Register(), TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, w.ReportsFolder));

        Assert.Equal("OPS_REPORT_DOES_NOT_CONFIRM", e.Code);
    }

    [Fact]
    public async Task Late_completion_leaves_a_decision_alone_that_may_still_be_running()
    {
        await using var w = new TrailWorld();
        await w.DecideAsync(writer: null);

        Assert.Equal(0, (await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.FromHours(1))).Attempted);
        Assert.Empty(w.LedgerBytes);
    }

    [Fact]
    public async Task An_old_ledger_that_is_not_the_one_whose_fingerprint_was_kept_is_not_used()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        var (old, bytes) = (w.LedgerPath + ".old", w.LedgerBytes);
        File.WriteAllBytes(old, bytes);
        File.WriteAllBytes(w.LedgerPath, []); // a new ledger begins; the first decision is only in the old one
        w.Custody.SaveTip(new KnownTip(TrailWorld.LedgerId, -1, Hashing.Genesis, 0));
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        await w.ExportAsync();
        VerificationReport Run(string sha) => w.Verify(VerificationProfile.Full, change: q => q with { PredecessorPath = old, PredecessorSha256 = sha }, save: false);

        var good = Run(Hashing.Sha256Hex(bytes));
        var bad = Run(Hashing.Sha256Hex("something else"u8));

        Assert.Equal(VerificationStatus.Valid, good.Overall);
        Assert.NotEqual(VerificationStatus.Valid, bad.Overall);
        Assert.Contains(bad.Findings, f => f.Code == "REC_PREDECESSOR_UNAVAILABLE");
        Assert.Contains(bad.Findings, f => f.Code == "REC_DECISION_NOT_PERSISTED");
    }

    [Fact]
    public async Task A_report_under_the_wrong_number_breaks_the_chain()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        w.Verify(VerificationProfile.Local);
        w.Verify(VerificationProfile.Local);
        File.Move(ReportChain.PathOf(w.ReportsFolder, 2), ReportChain.PathOf(w.ReportsFolder, 3));

        Assert.Throws<StrictFormatException>(() => ReportChain.Load(w.ReportsFolder));
    }
}
