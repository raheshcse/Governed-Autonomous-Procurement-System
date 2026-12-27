using System.Net;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Procurement.Api.Agent;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;

namespace Procurement.AuditTrail.Tests;

/// <summary>Phase 8: every part of the system together, over restarts: real requests, register, ledger, checkpoints, signatures, verifier, incident, human recovery, and requests again.</summary>
public class EndToEndLifecycleTests
{
    [Fact]
    public async Task From_the_first_request_through_damage_and_human_recovery_to_the_next_request()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        var answers = new List<Governed>();

        // 1. Normal work, over a restart.
        for (var start = 0; start < 2; start++)
        {
            await using var host = new GovernedHost(w);
            answers.Add(await host.RunAsync());
            answers.Add(await host.RunAsync(GovernedHost.Body(costCentre: null)));
        }

        Assert.Equal(["Allowed", "Denied", "Allowed", "Denied"], answers.Select(a => a.Decision));
        Assert.All(answers, a => Assert.Equal("Persisted", a.Persistence));

        // 2. Independent evidence: checkpoint, signatures, full check, confirmation back in the register.
        await w.WitnessAsync();
        var good = w.Verify(VerificationProfile.Full, authenticity: true);
        Assert.Equal((VerificationStatus.Valid, 4), (good.Overall, good.DecisionsChecked));
        Assert.Equal(4, await AuditOperations.ConfirmCheckpointsAsync(w.Register(), TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, w.ReportsFolder));

        // 3. Somebody changes a denial into an approval and repairs the whole chain. The running application sees that its own end of the ledger is gone.
        var original = w.LedgerBytes;
        w.RewriteWholeChain(13, p => p["governanceOutcome"] = "Allowed");
        Governed during;
        await using (var host = new GovernedHost(w))
        {
            during = await host.RunAsync();
            Assert.Equal(("Allowed", "NotPersisted", "WRT_VERIFY_FAILED"), (during.Decision, during.Persistence, during.Audit("reasonCode"))); // Q1: the decision is as before, the audit part says the truth
            Assert.Contains(host.Logs, l => l.Event.Name == "AuditTrailProblem" && Equals(l.Fields["DecisionId"], during.DecisionId));
        }

        var bad = w.Verify(VerificationProfile.Checkpointed);
        Assert.NotEqual(VerificationStatus.Valid, bad.Overall);

        // 4. Putting the old bytes back does not release the stop, and neither does a restart.
        var damaged = w.LedgerBytes;
        File.WriteAllBytes(w.LedgerPath, original);
        await using (var host = new GovernedHost(w))
        {
            Assert.Equal("WRT_QUARANTINED", (await host.RunAsync()).Audit("reasonCode"));
        }

        File.WriteAllBytes(w.LedgerPath, damaged);

        // 5. The application opened the incident by itself. One person is not enough; two named people authorise one exact successor.
        var log = w.Incidents();
        var incident = Assert.Single(log.Read().Incidents, i => i.Code == "WRT_VERIFY_FAILED").IncidentId;
        AuditOperations.ImportReport(log, w.ReportsFolder);
        AuditOperations.LinkQuarantine(w.Custody, log, incident);
        await Task.Delay(20);
        var next = Path.Combine(w.Folder, "ledger", "audit-2.jsonl");
        w.Decide(log, incident, ReviewAction.Acknowledge, "alice");
        w.Decide(log, incident, ReviewAction.AuthoriseRecovery, "alice", successor: "test-ledger-2");
        Assert.Equal("OPS_RECOVERY_NOT_AUTHORISED", Assert.Throws<OperationRefusedException>(() => new AuditOperations().StartSuccessor(w.Custody, log, incident, "test-ledger-2", next)).Code);
        w.Decide(log, incident, ReviewAction.AuthoriseRecovery, "bob", successor: "test-ledger-2");
        var identity = new AuditOperations().StartSuccessor(w.Custody, log, incident, "test-ledger-2", next);
        Assert.Equal(damaged, w.LedgerBytes); // the old file is evidence and stays exactly as it was

        // 6. Work goes on in the successor, and what could not be written before is written now, marked as late.
        Governed after;
        await using (var host = new GovernedHost(w))
        {
            after = await host.RunAsync();
            Assert.Equal(("Allowed", "Persisted"), (after.Decision, after.Persistence));
        }

        var late = await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(change: o => o.LedgerPath = next), TimeSpan.Zero);
        Assert.Equal((2, 2), (late.Attempted, late.Persisted));
        var second = LedgerScan.Read(File.ReadAllBytes(next));
        Assert.True(second.IsClean);
        Assert.Equal(21, second.Records.Count);
        Assert.Contains(during.DecisionId, second.Records.Select(r => r.DecisionId));

        // 7. The verifier confirms the successor, a person closes the incident. The decisions of the damaged ledger stay visible as not proven.
        var checkpoints = Path.Combine(w.Folder, "checkpoints", "checkpoints-2.jsonl");
        w.Custodian.Checkpoint("test-ledger-2", next, checkpoints, TrailWorld.CustodianLabel);
        VerificationRequest Successor(VerificationRequest r) => r with { LedgerId = "test-ledger-2", LedgerPath = next, CheckpointsPath = checkpoints, PredecessorPath = w.LedgerPath, PredecessorSha256 = identity.PredecessorSha256 };
        await w.ExportAsync();
        var whole = w.Verify(VerificationProfile.Full, change: Successor);
        Assert.NotEqual(VerificationStatus.Valid, whole.Overall); // the rewritten decision contradicts the register: that is never hidden by the recovery
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed, change: Successor).Overall);
        AuditOperations.RecordVerification(w.Custody, log, incident, w.ReportsFolder);
        Assert.Equal(IncidentState.Closed, w.Decide(log, incident, ReviewAction.Close, "alice").State);

        await using var last = new GovernedHost(w);
        _ = last.Services;
        Assert.Equal(GovernedHost.NoTraces, await last.OrderTracesAsync());
    }

    [Fact]
    public async Task Forty_requests_at_once_and_a_stop_right_after_lose_and_mix_nothing()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        Governed[] answers;
        await using (var host = new GovernedHost(w, settings: v => v["GovernanceAudit:TotalLimit"] = "00:00:02")) // the real default, so some answers may say "not known yet"
        {
            // Sign in once, before the requests start. The test client signs in the first time it is made and every other caller has to wait, blocking, for that. Forty waiting
            // thread-pool threads left the pool with none to finish the sign-in on, and stalled every test in this process for tens of seconds (audit writes then ran out of time).
            host.CreateClient().Dispose();
            answers = await Task.WhenAll(Enumerable.Range(0, 40).Select(i => Task.Run(() => host.RunAsync(GovernedHost.Body(costCentre: i % 2 == 0 ? "MFG-001" : null)))));
        }

        // Every answer is right, whatever the load did to the audit trail, and no answer got another one's result.
        Assert.All(answers.Select((a, i) => (a, i)), x => Assert.Equal(x.i % 2 == 0 ? "Allowed" : "Denied", x.a.Decision));
        Assert.Equal(40, answers.Select(a => a.DecisionId).Distinct().Count());
        var rows = (await w.Register().ListAsync(CancellationToken.None)).ToDictionary(r => r.GovernanceDecisionId);
        Assert.All(answers, a => Assert.True(a.Audit("registerStatus") != "Recorded" || rows.ContainsKey(a.DecisionId)));
        Assert.All(answers.Where(a => a.Persistence == "Persisted"), a => Assert.Equal(7, w.Scan().Records.Count(r => r.DecisionId == a.DecisionId)));

        // No row is missing. (That a stop really waits for rows still in the queue is shown in OperationsReviewTests.)
        Assert.Equal(40, rows.Count);

        var late = await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);
        Assert.Equal(late.Attempted, late.Persisted);
        Assert.Equal(280, w.Scan().Records.Count);
        foreach (var a in answers)
        {
            Assert.Equal(a.Decision, w.Scan().Records.Last(r => r.DecisionId == a.DecisionId).Text("governanceOutcome"));
        }

        await w.WitnessAsync();
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Full, authenticity: true).Overall);
    }

    [Fact]
    public async Task A_caller_who_leaves_during_the_model_step_leaves_no_half_decision()
    {
        await using var w = new TrailWorld();
        var reached = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var model = GovernedHost.Script(GovernedHost.Paper, 10);
        var search = model.Search;
        model.Search = async (input, tools) =>
        {
            reached.TrySetResult();
            await Task.Delay(300);
            await search(input, tools);
        };
        await using var host = new GovernedHost(w, model: model);
        using var client = host.CreateClient();
        using var gone = new CancellationTokenSource();

        var request = System.Net.Http.Json.HttpClientJsonExtensions.PostAsJsonAsync(client, "/api/procurement/runs", GovernedHost.Body(), gone.Token);
        await reached.Task.WaitAsync(TimeSpan.FromSeconds(60));
        gone.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);
        await Task.Delay(1500);

        // Either nothing at all, or one complete decision. Never a part.
        var rows = await w.Register().ListAsync(CancellationToken.None);
        Assert.True(rows.Count <= 1);
        Assert.Equal(rows.Count(r => r.LatestPersistenceStatus == LedgerPersistenceStatus.Persisted) * 7, w.LedgerBytes.Length == 0 ? 0 : w.Scan().Records.Count);
        Assert.Equal(GovernedHost.NoTraces, await host.OrderTracesAsync());
    }

    [Fact]
    public async Task An_application_without_any_governance_gate_clears_nothing()
    {
        await using var w = new TrailWorld();
        await using var host = new GovernedHost(w, services: s => s.RemoveAll<IProposalGovernanceGate>());

        var (status, json, _) = await host.PostAsync();

        Assert.Equal(HttpStatusCode.OK, status);
        var governance = json.GetProperty("governance");
        Assert.Equal(("NotEvaluated", false, false), (governance.GetProperty("decision").GetString(), governance.GetProperty("cleared").GetBoolean(), governance.GetProperty("procurementApproved").GetBoolean()));
    }
}
