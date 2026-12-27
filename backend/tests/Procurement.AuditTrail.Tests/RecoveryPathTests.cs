using AuditLedger.Format;
using AuditLedger.Verifier;
using Microsoft.EntityFrameworkCore;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;

namespace Procurement.AuditTrail.Tests;

/// <summary>Defects the reliability review proved: situations where writing stopped and people had no way to go on, or where a recovery step died half way.</summary>
public class RecoveryPathTests
{
    private static string Approve(TrailWorld w, string code, string? successor = null)
    {
        var log = w.Incidents();
        var id = log.Report(code, "test", TrailWorld.LedgerId, "x");
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        Thread.Sleep(5);
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice", successor: successor);
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob", successor: successor);
        return id;
    }

    private static async Task<TrailWorld> WorldAsync()
    {
        var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(1);
        return w;
    }

    [Fact]
    public async Task S1_The_first_try_long_after_the_decision_is_recorded_as_late()
    {
        await using var w = new TrailWorld();
        await w.DecideAsync(writer: null);

        await new AuditOperations(new LaterClock()).CompleteLateAsync(w.Register(), w.Register(), new GovernanceAuditLedgerWriter(w.Options(), w.Register(), new LaterClock()), TimeSpan.Zero);

        Assert.Equal(7, w.Scan().Records.Count);
        Assert.All(w.Scan().Records, r => Assert.Equal((true, "LEDGER_UNAVAILABLE"), ((bool)r.Payload["recordedLate"]!, r.Text("delayReasonCode"))));
    }

    private sealed class LaterClock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.UtcNow.AddMinutes(10);
    }

    [Fact]
    public async Task S4_A_successor_start_that_died_half_way_can_be_finished_with_the_same_approval()
    {
        await using var w = await WorldAsync();
        w.Custody.QuarantineByHand("TEST_STOP", DateTimeOffset.UtcNow);
        var next = Path.Combine(w.Folder, "ledger", "second.jsonl");
        var id = Approve(w, "WRT_DUPLICATE_DECISION", "L2");
        w.Custody.Initialise("L2", next, DateTimeOffset.UtcNow, "died after this"); // ... before the quarantine was lifted, and before the last two files existed
        File.Delete(next);
        File.Delete(w.Custody.TipPath);

        var identity = new AuditOperations().StartSuccessor(w.Custody, w.Incidents(), id, "L2", next);

        Assert.Equal(("L2", TrailWorld.LedgerId), (identity.LedgerId, identity.PredecessorLedgerId));
        Assert.Null(w.Custody.Quarantine());
        var (status, _) = await w.DecideAsync(w.Writer(change: o => o.LedgerPath = next));
        Assert.Equal(LedgerPersistenceStatus.Persisted, status.Persistence);
    }

    [Theory]
    [InlineData("nothing wrong", false)]
    [InlineData("tip unreadable", true)]
    [InlineData("tip missing", true)]
    [InlineData("quarantine unreadable", false)]
    [InlineData("ledger gone", true)]
    [InlineData("ledger damaged", true)]
    public async Task S5_S8_Stopping_by_hand_opens_the_way_to_a_reviewed_recovery(string fault, bool needsSuccessor)
    {
        await using var w = await WorldAsync();
        switch (fault)
        {
            case "tip unreadable": File.WriteAllText(w.Custody.TipPath, ""); break;
            case "tip missing": File.Delete(w.Custody.TipPath); break;
            case "quarantine unreadable": File.WriteAllText(Path.Combine(w.Folder, "custody", "ledger-quarantine.json"), ""); break;
            case "ledger gone": File.Delete(w.LedgerPath); break;
            case "ledger damaged": w.WriteLines(w.Lines().Take(6).Append("{}")); break;
        }

        w.Custody.QuarantineByHand("OPERATOR_STOP", DateTimeOffset.UtcNow);

        Assert.Equal(needsSuccessor, w.Custody.Quarantine()!.LedgerDamaged);
        Assert.Equal(AuditReasonCodes.LedgerQuarantined, (await w.DecideAsync(w.Writer())).Status.ReasonCode);
        var id = Approve(w, "WRT_DUPLICATE_DECISION", "L2");
        if (needsSuccessor)
        {
            Assert.ThrowsAny<Exception>(() => new AuditOperations().LiftQuarantine(w.Custody, w.Incidents(), id));
            Assert.NotNull(w.Custody.Quarantine());
            new AuditOperations().StartSuccessor(w.Custody, w.Incidents(), id, "L2", Path.Combine(w.Folder, "ledger", "second.jsonl"));
        }
        else
        {
            new AuditOperations().LiftQuarantine(w.Custody, w.Incidents(), id);
        }

        Assert.Null(w.Custody.Quarantine());
    }

    [Fact]
    public async Task S7_A_report_that_was_only_half_written_does_not_break_the_chain()
    {
        await using var w = await WorldAsync();
        w.Verify(VerificationProfile.Local);
        File.WriteAllText(ReportChain.PathOf(w.ReportsFolder, 2) + ".tmp", "{\"half");

        var r = w.Verify(VerificationProfile.Local);

        Assert.Equal(VerificationStatus.Valid, r.Overall);
        Assert.Equal(2, ReportChain.Load(w.ReportsFolder).Count);
    }

    private sealed class CannotFinish(IGovernanceDecisionRegister inner) : IGovernanceDecisionRegister
    {
        public Task<RegisterResult> RecordAsync(GovernanceDecisionRecord r, CancellationToken ct) => inner.RecordAsync(r, ct);

        public Task<RegisterResult> UpdateStatusAsync(string id, LedgerPersistenceStatus expected, LedgerPersistenceStatus next, string? reason, CancellationToken ct) =>
            next == LedgerPersistenceStatus.AttemptPending ? inner.UpdateStatusAsync(id, expected, next, reason, ct) : Task.FromResult(new RegisterResult(RegisterOutcome.Unavailable, null, AuditReasonCodes.RegisterUnavailable));

        public Task<GovernanceDecisionRecord?> FindAsync(string id, CancellationToken ct) => inner.FindAsync(id, ct);
    }

    [Fact]
    public async Task S11_Late_completion_does_not_count_a_decision_whose_result_was_not_saved()
    {
        await using var w = new TrailWorld();
        await w.DecideAsync(writer: null);

        var late = await new AuditOperations().CompleteLateAsync(new CannotFinish(w.Register()), w.Register(), w.Writer(), TimeSpan.Zero);

        Assert.Equal((1, 0), (late.Attempted, late.Persisted));
        Assert.Equal("Unconfirmed", late.Results[0].Status);
    }
}
