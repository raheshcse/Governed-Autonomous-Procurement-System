using System.Reflection;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Procurement.Api.Agent;
using Procurement.Api.GovernanceAudit;
using Procurement.Api.Operations;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;
using Procurement.Infrastructure.GovernanceAudit;
using SuperSemantics.Vsl;

namespace Procurement.AuditTrail.Tests;

/// <summary>The findings V1 to V16 of the independent review of Phases 8 and 9 (27 December 2026), each repeated as the reviewer proved it.</summary>
public class OperationsReviewTests
{
    private const string L = TrailWorld.LedgerId;

    private static BackupSource Source(TrailWorld w) => new()
    {
        AuditDatabase = w.DatabasePath, CustodyFolder = Path.Combine(w.Folder, "custody"), CheckpointsFolder = Path.Combine(w.Folder, "checkpoints"), RegistryFile = w.RegistryPath, ReportsFolder = w.ReportsFolder,
        IncidentsFile = File.Exists(w.IncidentsPath) ? w.IncidentsPath : null,
    };

    private static void Lose(TrailWorld w, params string[] folders)
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in folders.Where(f => Directory.Exists(Path.Combine(w.Folder, f))))
        {
            Directory.Delete(Path.Combine(w.Folder, f), true);
        }
    }

    private static async Task<TrailWorld> WorldAsync()
    {
        var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(2);
        await w.WitnessAsync();
        return w;
    }

    private static string Refused(Action a) => Assert.Throws<OperationRefusedException>(a).Code;

    private static async Task<string?> NextWriteAsync(TrailWorld w, Action<AuditLedgerOptions>? change = null)
    {
        var (status, _) = await w.DecideAsync(w.Writer(change: change));
        return status.Persistence == LedgerPersistenceStatus.Persisted ? "WRITTEN" : status.ReasonCode;
    }

    private static string Authorised(TrailWorld w)
    {
        var log = w.Incidents();
        var id = log.Report("WRT_QUARANTINED", "operator", L, "x");
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        Thread.Sleep(20);
        if (log.Find(id)!.State == IncidentState.Open)
        {
            w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        }

        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        return id;
    }

    // ---------- V1, V2, V16: restore and the stop ----------

    [Fact]
    public async Task V1_A_practice_restore_into_the_live_folders_cannot_release_a_stop()
    {
        await using var w = await WorldAsync();
        var backup = Path.Combine(w.Folder, "b");
        AuditBackup.Create(Source(w), backup, DateTimeOffset.UtcNow);
        w.Custody.QuarantineByHand("FORGERY", DateTimeOffset.UtcNow);
        Lose(w, "ledger", "custody");

        Assert.Equal("OPS_RESTORE_FOLDER_NOT_EMPTY", Refused(() => AuditBackup.Restore(backup, w.Folder, null, true, DateTimeOffset.UtcNow)));
        Assert.Equal("OPS_RESTORE_FOLDER_NOT_EMPTY", Refused(() => AuditBackup.Restore(backup, w.Folder, null, false, DateTimeOffset.UtcNow)));
        Assert.False(Directory.Exists(Path.Combine(w.Folder, "custody")));
    }

    [Fact]
    public async Task V1_The_custody_files_of_a_practice_restore_do_not_open_the_real_ledger()
    {
        await using var w = await WorldAsync();
        var backup = Path.Combine(w.Folder, "b");
        AuditBackup.Create(Source(w), backup, DateTimeOffset.UtcNow);
        w.Custody.QuarantineByHand("FORGERY", DateTimeOffset.UtcNow);
        var practice = Path.Combine(w.Folder, "practice");
        AuditBackup.Restore(backup, practice, null, false, DateTimeOffset.UtcNow);
        var before = w.LedgerBytes;

        Assert.Equal("WRT_QUARANTINED", await NextWriteAsync(w, o => o.CustodyFolder = Path.Combine(practice, "custody")));
        Assert.Equal(before, w.LedgerBytes);
    }

    [Theory]
    [InlineData("everything lost")]
    [InlineData("quarantine and incident log survived")]
    public async Task V2_Approvals_for_an_older_quarantine_do_not_open_a_restored_ledger(string how)
    {
        await using var w = await WorldAsync();
        var early = Path.Combine(w.Folder, "early");
        var earlyManifest = AuditBackup.Create(Source(w), early, DateTimeOffset.UtcNow);
        w.Custody.QuarantineByHand("OLD_REASON", DateTimeOffset.UtcNow);
        var incident = Authorised(w);
        var late = Path.Combine(w.Folder, "late");
        var lateManifest = AuditBackup.Create(Source(w), late, DateTimeOffset.UtcNow); // approved, but not lifted yet
        if (how == "everything lost")
        {
            new AuditOperations().LiftQuarantine(w.Custody, w.Incidents(), incident);
            await w.DecideManyAsync(1);
            w.Custody.QuarantineByHand("NEW_FORGERY", DateTimeOffset.UtcNow);
            Lose(w, "ledger", "custody", "checkpoints", "reports", "incidents", "db");
            File.Delete(w.RegistryPath);
            AuditBackup.Restore(late, null, lateManifest.Digest(), false, DateTimeOffset.UtcNow);
        }
        else
        {
            var quarantine = File.ReadAllBytes(w.Custody.QuarantinePath);
            Lose(w, "ledger", "custody", "db");
            Directory.CreateDirectory(Path.Combine(w.Folder, "custody"));
            File.WriteAllBytes(w.Custody.QuarantinePath, quarantine);
            AuditBackup.Restore(early, null, earlyManifest.Digest(), true, DateTimeOffset.UtcNow);
        }

        Assert.Equal(AuditBackup.RestoredReason, w.Custody.Quarantine()!.ReasonCode);
        Assert.Contains("QUARANTINE_REPLACED", File.ReadAllText(w.Custody.HistoryPath));
        Assert.Equal("OPS_RECOVERY_NOT_AUTHORISED", Refused(() => new AuditOperations().LiftQuarantine(w.Custody, w.Incidents(), incident)));
        Assert.Equal("WRT_QUARANTINED", await NextWriteAsync(w));

        // New decisions about exactly this quarantine do open it.
        new AuditOperations().LiftQuarantine(w.Custody, w.Incidents(), Authorised(w));
        Assert.Equal("WRITTEN", await NextWriteAsync(w));
    }

    [Theory]
    [InlineData("custody")]
    [InlineData("db")]
    [InlineData("reports")]
    [InlineData("ledger")]
    public async Task V2_Any_part_that_can_hide_a_problem_brings_the_stop_with_it(string lost)
    {
        await using var w = await WorldAsync();
        w.Verify(VerificationProfile.Full);
        var backup = Path.Combine(w.Folder, "b");
        var manifest = AuditBackup.Create(Source(w), backup, DateTimeOffset.UtcNow);
        Lose(w, lost);

        Assert.True(AuditBackup.Restore(backup, null, manifest.Digest(), true, DateTimeOffset.UtcNow).Quarantined);
        Assert.Equal("WRT_QUARANTINED", await NextWriteAsync(w));
    }

    [Fact]
    public async Task V2_A_ledger_that_was_called_damaged_stays_damaged_after_a_restore()
    {
        await using var w = await WorldAsync();
        var backup = Path.Combine(w.Folder, "b");
        w.Custody.PlaceQuarantine(new QuarantineRecord(L, "X", null, DateTimeOffset.UtcNow, 0, LedgerCustody.NoFingerprint, true));
        var manifest = AuditBackup.Create(Source(w), backup, DateTimeOffset.UtcNow);
        Lose(w, "ledger");

        AuditBackup.Restore(backup, null, manifest.Digest(), true, DateTimeOffset.UtcNow);

        Assert.True(w.Custody.Quarantine()!.LedgerDamaged);
    }

    [Theory]
    [InlineData("register")]
    [InlineData("incident log")]
    public async Task V16_X2_A_register_or_incident_log_that_comes_back_alone_needs_to_know_which_ledger_to_stop(string part)
    {
        await using var w = await WorldAsync();
        w.Incidents().Report("REG_UNAVAILABLE", "t", L, "x");
        var backup = Path.Combine(w.Folder, "b");
        var manifest = AuditBackup.Create(part == "register" ? new BackupSource { AuditDatabase = w.DatabasePath } : new BackupSource { IncidentsFile = w.IncidentsPath }, backup, DateTimeOffset.UtcNow);
        Lose(w, part == "register" ? "db" : "incidents");
        RestoreResult Restore(string? custody) => AuditBackup.Restore(backup, null, manifest.Digest(), false, DateTimeOffset.UtcNow, custody);

        Assert.Equal("OPS_RESTORE_NEEDS_CUSTODY", Refused(() => Restore(null)));
        Assert.Equal("OPS_NO_LEDGER_IDENTITY", Refused(() => Restore(Path.Combine(w.Folder, "wrong"))));
        Assert.True(Restore(Path.Combine(w.Folder, "custody")).Quarantined);

        Assert.Equal((L, false), (w.Custody.Quarantine()!.LedgerId, w.Custody.Quarantine()!.LedgerDamaged));
        Lose(w, part == "register" ? "db" : "incidents");
        Assert.False(Restore(AuditBackup.NoLedger).Quarantined);
    }

    // ---------- V3: a verifier stop is not forgotten ----------

    private static async Task<TrailWorld> StoppedByReportAsync()
    {
        var w = await WorldAsync();
        w.Verify(VerificationProfile.Full);
        var id = (await w.DecideManyAsync(1))[0];
        using (var c = new SqliteConnection($"Data Source={w.DatabasePath};Pooling=False"))
        {
            c.Open();
            using var q = c.CreateCommand();
            q.CommandText = $"DELETE FROM GovernanceDecisionRecords WHERE GovernanceDecisionId='{id}'"; // now the ledger holds a decision that nobody registered
            q.ExecuteNonQuery();
        }

        await w.WitnessAsync();
        Assert.True(w.Verify(VerificationProfile.Full).BlocksAppend);
        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, o => o.VerifierReportPath = Path.Combine(w.ReportsFolder, "latest.json")));
        return w;
    }

    [Theory]
    [InlineData("reports folder gone")]
    [InlineData("newer reports gone")]
    [InlineData("another empty folder in the settings")]
    [InlineData("no report path in the settings")]
    [InlineData("state unreadable")]
    public async Task V3_A_restart_without_the_reports_does_not_forget_the_stop(string how)
    {
        await using var w = await StoppedByReportAsync();
        var path = Path.Combine(w.ReportsFolder, "latest.json");
        switch (how)
        {
            case "reports folder gone": Lose(w, "reports"); break;
            case "newer reports gone": File.Delete(ReportChain.PathOf(w.ReportsFolder, 2)); File.Copy(ReportChain.PathOf(w.ReportsFolder, 1), path, true); break;
            case "another empty folder in the settings": path = Path.Combine(w.Folder, "new-reports", "latest.json"); break;
            case "no report path in the settings": path = string.Empty; break;
            case "state unreadable": File.WriteAllText(w.Custody.ReportStatePath, "x"); break;
        }

        Assert.NotEqual("WRITTEN", await NextWriteAsync(w, o => o.VerifierReportPath = path));
    }

    [Fact]
    public async Task V3_A_good_newer_report_still_releases_the_writer_after_a_restart()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        Action<AuditLedgerOptions> watch = o => o.VerifierReportPath = Path.Combine(w.ReportsFolder, "latest.json");
        var custody = w.Custody;
        custody.SaveReportState(new ReportState(Path.GetFullPath(w.ReportsFolder) + "|" + L, 0, "", "", new Dictionary<string, string> { [Property.Chain] = "INCOMPLETE|" }));
        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, watch));

        w.Verify(VerificationProfile.Local); // checks the chain and finds it good

        Assert.Equal("WRITTEN", await NextWriteAsync(w, watch));
        Assert.Empty(custody.ReportState()!.Stops);
    }

    // ---------- W1 to W6: the second look at these fixes ----------

    private static Action<AuditLedgerOptions> Watch(string folder) => o => o.VerifierReportPath = Path.Combine(folder, "latest.json");

    private static async Task ForgeAsync(TrailWorld w)
    {
        var id = (await w.DecideManyAsync(1))[0];
        await using var c = new SqliteConnection($"Data Source={w.DatabasePath};Pooling=False");
        await c.OpenAsync();
        await using var q = c.CreateCommand();
        q.CommandText = $"DELETE FROM GovernanceDecisionRecords WHERE GovernanceDecisionId='{id}'";
        await q.ExecuteNonQueryAsync();
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(4)]
    public async Task W1_Reports_that_are_numbered_anew_are_all_read(int newReports)
    {
        await using var w = await WorldAsync();
        for (var i = 0; i < 3; i++)
        {
            w.Verify(VerificationProfile.Full);
        }

        Assert.Equal("WRITTEN", await NextWriteAsync(w, Watch(w.ReportsFolder)));
        Lose(w, "reports");
        await ForgeAsync(w);
        await w.WitnessAsync();
        for (var i = 0; i < newReports; i++)
        {
            Assert.True(w.Verify(VerificationProfile.Full).BlocksAppend);
            Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, Watch(w.ReportsFolder)));
            await w.ExportAsync();
        }
    }

    [Fact]
    public async Task W1_Also_when_the_new_numbers_have_caught_up_before_the_writer_looks()
    {
        await using var w = await WorldAsync();
        w.Verify(VerificationProfile.Full);
        w.Verify(VerificationProfile.Full);
        Assert.Equal("WRITTEN", await NextWriteAsync(w, Watch(w.ReportsFolder)));
        Lose(w, "reports");
        await ForgeAsync(w);
        await w.WitnessAsync();
        w.Verify(VerificationProfile.Full);
        w.Verify(VerificationProfile.Full);

        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, Watch(w.ReportsFolder)));
    }

    [Theory]
    [InlineData("read again")]
    [InlineData("other folder, numbered")]
    [InlineData("other folder, one file")]
    public async Task X1_An_old_good_report_never_releases_a_later_stop(string how)
    {
        await using var w = await StoppedByReportAsync(); // report 1 is good and older, report 2 stops
        var folder = w.ReportsFolder;
        if (how == "read again")
        {
            File.Delete(ReportChain.PathOf(folder, 2));
            File.Copy(ReportChain.PathOf(folder, 1), ReportChain.LatestPath(folder), true);
            w.Verify(VerificationProfile.Local); // newer, but it did not look at the register
        }
        else
        {
            folder = Directory.CreateDirectory(Path.Combine(w.Folder, "elsewhere")).FullName;
            File.Copy(ReportChain.PathOf(w.ReportsFolder, 1), how == "other folder, numbered" ? ReportChain.PathOf(folder, 1) : ReportChain.LatestPath(folder));
        }

        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, Watch(folder)));
        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, Watch(folder)));
    }

    [Fact]
    public async Task X3_A_report_with_an_unreadable_time_stops_the_writer_each_time()
    {
        await using var w = await WorldAsync();
        w.Verify(VerificationProfile.Full);
        var path = ReportChain.PathOf(w.ReportsFolder, 1);
        File.WriteAllText(path, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(path), "\"startedAt\":\"[^\"]*\"", "\"startedAt\":\"yesterday\""));

        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, Watch(w.ReportsFolder)));
        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, Watch(w.ReportsFolder)));
    }

    [Fact]
    public async Task W6_After_an_honest_loss_of_the_reports_one_new_good_report_is_enough_and_old_ones_are_not()
    {
        await using var w = await WorldAsync();
        w.Verify(VerificationProfile.Full);
        var old = w.LatestReport;
        w.Verify(VerificationProfile.Full);
        Assert.Equal("WRITTEN", await NextWriteAsync(w, Watch(w.ReportsFolder)));
        Lose(w, "reports");
        Directory.CreateDirectory(w.ReportsFolder);
        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, Watch(w.ReportsFolder)));
        File.WriteAllBytes(ReportChain.PathOf(w.ReportsFolder, 1), old);
        File.WriteAllBytes(ReportChain.LatestPath(w.ReportsFolder), old);
        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, Watch(w.ReportsFolder)));

        w.Verify(VerificationProfile.Local);

        Assert.Equal("WRITTEN", await NextWriteAsync(w, Watch(w.ReportsFolder)));
    }

    [Fact]
    public async Task W2_Approvals_that_were_taken_back_do_not_return_with_an_older_incident_log()
    {
        await using var w = await WorldAsync();
        w.Custody.QuarantineByHand("X", DateTimeOffset.UtcNow);
        var id = Authorised(w);
        var backup = Path.Combine(w.Folder, "b");
        var manifest = AuditBackup.Create(Source(w), backup, DateTimeOffset.UtcNow);
        w.Decide(w.Incidents(), id, ReviewAction.RejectRecovery, "alice");
        Lose(w, "incidents");

        var back = AuditBackup.Restore(backup, null, manifest.Digest(), true, DateTimeOffset.UtcNow);

        Assert.True(back.Quarantined);
        Assert.Equal("OPS_RECOVERY_NOT_AUTHORISED", Refused(() => new AuditOperations().LiftQuarantine(w.Custody, w.Incidents(), id)));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task W3_One_old_report_file_does_not_wipe_out_a_known_stop(bool sameLedger)
    {
        await using var w = await StoppedByReportAsync();
        var other = Directory.CreateDirectory(Path.Combine(w.Folder, "other-reports")).FullName;
        var good = File.ReadAllText(ReportChain.PathOf(w.ReportsFolder, 1));
        File.WriteAllText(Path.Combine(other, "latest.json"), sameLedger ? good.Replace("\"register\":\"CHECKED\"", "\"register\":\"NOT_CHECKED\"", StringComparison.Ordinal) : good.Replace(L, "another", StringComparison.Ordinal));

        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w, Watch(other)));
    }

    [Fact]
    public async Task W4_A_stop_is_kept_although_the_report_after_it_cannot_be_read()
    {
        await using var w = await WorldAsync();
        await ForgeAsync(w);
        await w.WitnessAsync();
        Assert.True(w.Verify(VerificationProfile.Full).BlocksAppend);
        File.WriteAllText(ReportChain.PathOf(w.ReportsFolder, 2), "broken");
        Assert.NotEqual("WRITTEN", await NextWriteAsync(w, Watch(w.ReportsFolder)));

        Assert.Equal("WRT_PROFILE_INSUFFICIENT", await NextWriteAsync(w)); // after a restart, without any report path

        await using var host = new GovernedHost(w);
        using var client = host.CreateClient();
        Assert.Contains("WRT_PROFILE_INSUFFICIENT", await client.GetStringAsync(OperationalHealth.ReadyPath)); // and an operator can see it
    }

    [Fact]
    public async Task W5_From_a_record_of_the_reports_that_cannot_be_read_there_is_a_way_back_by_two_people()
    {
        await using var w = await WorldAsync();
        w.Verify(VerificationProfile.Full);
        Assert.Equal("WRITTEN", await NextWriteAsync(w, Watch(w.ReportsFolder)));
        File.WriteAllText(w.Custody.ReportStatePath, "x");
        Assert.NotEqual("WRITTEN", await NextWriteAsync(w, Watch(w.ReportsFolder)));

        w.Custody.QuarantineByHand("OPERATOR_STOP", DateTimeOffset.UtcNow);
        new AuditOperations().LiftQuarantine(w.Custody, w.Incidents(), Authorised(w));

        Assert.Equal("WRITTEN", await NextWriteAsync(w, Watch(w.ReportsFolder)));
    }

    [Fact]
    public async Task W7_When_the_incident_folder_is_back_the_problem_is_written_without_waiting_for_another()
    {
        await using var w = new TrailWorld();
        Lose(w, "incidents");
        await using var sink = new IncidentProblemSink(w.Incidents(), L, interval: TimeSpan.FromMilliseconds(50));
        sink.Report(new AuditProblem("REG_UNAVAILABLE", "test", "d1", DateTimeOffset.UtcNow));
        await UntilAsync(() => sink.IsFailing);

        Directory.CreateDirectory(Path.Combine(w.Folder, "incidents"));

        await UntilAsync(() => !sink.IsFailing);
        Assert.Equal(1, Assert.Single(w.Incidents().Read().Incidents).Occurrences);
    }

    private static async Task UntilAsync(Func<bool> done)
    {
        for (var i = 0; i < 400 && !done(); i++)
        {
            await Task.Delay(25);
        }

        Assert.True(done());
    }

    // ---------- V4: predecessor ----------

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(14)]
    public async Task V4_A_piece_of_the_same_ledger_does_not_explain_what_is_missing(int skip)
    {
        await using var w = await WorldAsync();
        await w.DecideManyAsync(1);
        var lines = w.Lines();
        w.WriteLines(lines.Take(14)); // the last decision was cut off
        var old = Path.Combine(w.Folder, "old.jsonl");
        File.WriteAllText(old, string.Concat(lines.Skip(skip).Select(l => l + "\n")));
        var checkpoints = Path.Combine(w.Folder, "checkpoints", "n.jsonl");
        w.Custodian.Checkpoint(L, w.LedgerPath, checkpoints, "c");
        await w.ExportAsync();

        var r = w.Verify(VerificationProfile.Full, change: x => x with { CheckpointsPath = checkpoints, PredecessorPath = old, PredecessorSha256 = Hashing.Sha256Hex(File.ReadAllBytes(old)) }, save: false);

        Assert.NotEqual(VerificationStatus.Valid, r.Overall);
        Assert.Contains(r.Findings, f => f.Code == "REC_PREDECESSOR_INCONSISTENT");
    }

    // ---------- V6, V14 and the shutdown ----------

    private sealed class FailsFor(int id) : ILogger
    {
        public List<int> Written { get; } = [];

        public IDisposable? BeginScope<T>(T state) where T : notnull => null;

        public bool IsEnabled(LogLevel level) => true;

        public void Log<T>(LogLevel level, EventId e, T state, Exception? ex, Func<T, Exception?, string> f)
        {
            if (e.Id == id)
            {
                throw new IOException("disk full");
            }

            Written.Add(e.Id);
        }
    }

    [Theory]
    [InlineData(9001)]
    [InlineData(9002)]
    [InlineData(9003)]
    public void V14_One_event_that_cannot_be_written_does_not_hide_the_others(int broken)
    {
        var logger = new FailsFor(broken);

        OperationalLog.Decision(logger, "r", ProposalGovernanceGate.NotEvaluated("TerminalState"), GovernanceAuditSummary.NotRecorded("d", "REG_UNAVAILABLE", false), TimeSpan.Zero);

        OperationalLog.Decision(new FailsFor(0), "r", ProposalGovernanceGate.NotEvaluated() with { Conditions = null! }, null!, TimeSpan.Zero); // never throws
        Assert.Equal(new[] { 9001, 9002, 9003 }.Where(i => i != broken), logger.Written.Order());
    }

    [Fact]
    public async Task L5_A_normal_stop_waits_for_a_row_that_is_still_in_the_queue()
    {
        await using var w = new TrailWorld();
        var host = new GovernedHost(w, settings: v => v["GovernanceAudit:TotalLimit"] = "00:00:00.300");
        _ = host.Services;
        var turn = typeof(GovernanceAuditWriteCoordinator).GetMethod("TurnFor", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, [$"Data Source={w.DatabasePath};Pooling=False"])!;
        var gate = (SemaphoreSlim)turn.GetType().GetProperty("Gate", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(turn)!;
        await gate.WaitAsync();
        Assert.Equal("Unconfirmed", (await host.RunAsync()).Audit("registerStatus"));
        var release = Task.Run(async () =>
        {
            await Task.Delay(2000);
            gate.Release();
        });

        await host.DisposeAsync();

        Assert.Single(await w.Register().ListAsync(CancellationToken.None));
        await release;
    }

    [Fact]
    public async Task Governance_that_is_not_active_is_not_ready()
    {
        await using var w = new TrailWorld();
        await using var host = new GovernedHost(w, services: s => s.Replace(ServiceDescriptor.Singleton(_ => Governance.Specifications.ProcurementGovernanceSpecification.Create(new Governance.Policies.GovernancePolicyOptions()))));
        using var client = host.CreateClient();

        var answer = await client.GetAsync(OperationalHealth.ReadyPath);

        Assert.Equal(System.Net.HttpStatusCode.ServiceUnavailable, answer.StatusCode);
        Assert.Contains("GOV_NOT_ACTIVE", await answer.Content.ReadAsStringAsync());
    }

    // ---------- V7 to V10: what a backup holds ----------

    [Theory]
    [InlineData("tip unreadable")]
    [InlineData("identity unreadable")]
    [InlineData("quarantine unreadable")]
    [InlineData("ledger missing")]
    public async Task V7_Broken_evidence_can_be_backed_up_and_is_called_broken(string how)
    {
        await using var w = await WorldAsync();
        switch (how)
        {
            case "tip unreadable": File.WriteAllText(w.Custody.TipPath, "x"); break;
            case "identity unreadable": File.WriteAllText(w.Custody.IdentityPath, "x"); break;
            case "quarantine unreadable": File.WriteAllText(w.Custody.QuarantinePath, "x"); break;
            case "ledger missing": File.Delete(w.LedgerPath); break;
        }

        var backup = Path.Combine(w.Folder, "b");
        var manifest = AuditBackup.Create(Source(w), backup, DateTimeOffset.UtcNow);

        Assert.Equal(how == "quarantine unreadable", manifest.LedgerSound);
        Assert.Contains(manifest.Items, i => i.Name == "custody/ledger-identity.json");
        AuditBackup.Verify(backup, manifest.Digest());
        Lose(w, "ledger", "custody", "checkpoints", "reports", "db", "incidents");
        File.Delete(w.RegistryPath);
        AuditBackup.Restore(backup, null, manifest.Digest(), false, DateTimeOffset.UtcNow);
        Assert.NotNull(w.Custody.Quarantine());
        Assert.NotEqual("WRITTEN", await NextWriteAsync(w));
    }

    [Fact]
    public async Task V8_V9_V10_Names_keys_and_torn_pieces()
    {
        await using var w = await WorldAsync();
        var folder = Path.Combine(w.Folder, "checkpoints");
        var only = new BackupSource { CheckpointsFolder = folder };
        var n = 0;
        string Try(string name, byte[] content)
        {
            var file = Path.Combine(folder, name);
            File.WriteAllBytes(file, content);
            var code = Refused(() => AuditBackup.Create(only, Path.Combine(w.Folder, "n" + n++), DateTimeOffset.UtcNow));
            File.Delete(file);
            return code;
        }

        if (OperatingSystem.IsLinux())
        {
            Assert.Equal("OPS_BACKUP_NAME_NOT_SUPPORTED", Try("a:b.txt", [1]));
            Assert.Equal("OPS_BACKUP_NAME_NOT_SUPPORTED", Try("Checkpoints.jsonl", [1]));
        }

        using var key = System.Security.Cryptography.ECDsa.Create(System.Security.Cryptography.ECCurve.NamedCurves.nistP256);
        Assert.Equal("OPS_PRIVATE_KEY_IN_BACKUP", Try("k.der", key.ExportPkcs8PrivateKey()));
        Assert.Equal("OPS_PRIVATE_KEY_IN_BACKUP", Try("k.txt", System.Text.Encoding.ASCII.GetBytes(new string('#', 5000) + "\n" + key.ExportPkcs8PrivateKeyPem())));

        w.Incidents().Report("REG_UNAVAILABLE", "t", L, "x");
        File.AppendAllText(w.IncidentsPath, "{half");
        w.Incidents().SetAsideTornLine(DateTimeOffset.UtcNow);
        Assert.Contains(AuditBackup.Create(new BackupSource { IncidentsFile = w.IncidentsPath }, Path.Combine(w.Folder, "i"), DateTimeOffset.UtcNow).Items, i => i.Name.Contains(".torn-", StringComparison.Ordinal));
    }

    [Fact]
    public async Task An_old_write_ahead_log_or_a_damaged_database_is_never_mixed_into_a_restore_or_a_backup()
    {
        await using var w = await WorldAsync();
        var backup = Path.Combine(w.Folder, "b");
        var manifest = AuditBackup.Create(Source(w), backup, DateTimeOffset.UtcNow);
        Lose(w, "db");
        Directory.CreateDirectory(Path.Combine(w.Folder, "db"));
        File.WriteAllText(w.DatabasePath + "-wal", "old");
        Assert.Equal("OPS_RESTORE_WOULD_OVERWRITE", Refused(() => AuditBackup.Restore(backup, null, manifest.Digest(), true, DateTimeOffset.UtcNow)));

        // A page in the middle is destroyed. SQLite copies it without a word; only the check of the copy finds it.
        var bytes = File.ReadAllBytes(Path.Combine(backup, "databases", "governance-audit.db"));
        for (var i = 4096; i < Math.Min(bytes.Length, 4096 * 3); i++)
        {
            bytes[i] = 0xEE;
        }

        var damaged = Path.Combine(w.Folder, "damaged.db");
        File.WriteAllBytes(damaged, bytes);
        Assert.Equal("OPS_DATABASE_DAMAGED", Refused(() => AuditBackup.Create(new BackupSource { AuditDatabase = damaged }, Path.Combine(w.Folder, "d"), DateTimeOffset.UtcNow)));
    }

    // ---------- V11, V12, V13 ----------

    [Theory]
    [InlineData("\0")]
    [InlineData("\0\0")]
    [InlineData("\rx")]
    [InlineData("}}}")]
    public async Task V11_A_whole_statement_is_never_set_aside_whatever_follows_it(string tail)
    {
        await using var w = new TrailWorld();
        for (var i = 0; i < 2; i++)
        {
            await w.DecideManyAsync(1);
            w.Custodian.Checkpoint(L, w.LedgerPath, w.CheckpointsPath, "c");
        }

        var text = File.ReadAllText(w.CheckpointsPath)[..^1] + tail;
        File.WriteAllText(w.CheckpointsPath, text);

        Assert.Equal("EVD_LAST_LINE_IS_WHOLE", Refused(() => new AuditOperations().SetAsideTornLine(w.Incidents(), w.CheckpointsPath)));
        Assert.Equal(text, File.ReadAllText(w.CheckpointsPath));
    }

    [Fact]
    public async Task V12_The_operator_tool_refuses_mistyped_repeated_and_unreadable_options()
    {
        await using var w = await WorldAsync();
        string F(string n) => Path.Combine(w.Folder, n);
        async Task<int> Exit(params string[] a) => (await TrailWorld.RunAsync("Procurement.AuditOps", null, a)).Exit;
        Assert.Equal(0, await Exit("backup", "--out", F("m1"), "--registry", w.RegistryPath));

        Assert.Equal(2, await Exit("backup", "--out", F("m2"), "--registry", F("nope"), "--registry", w.RegistryPath));
        Assert.Equal(2, await Exit("incidents", "--log", w.IncidentsPath, "--registry", w.RegistryPath, "--root", "x", "--min-registry-version", "abc"));
        Assert.Equal(2, await Exit("verify-backup", "--backup", F("m1"), "--manifest-sha265", new string('0', 64)));
        Assert.Equal(2, await Exit("verify-backup", "--backup", F("m1"), "--manifest", new string('0', 64))); // the beginning of a name is not the name
        Assert.Equal(2, await Exit("verify-backup", "--backup", F("m1"), "--evidence-digest", "x")); // an option of another command
        Assert.Equal(2, await Exit("restore", "--backup", F("m1"), "--to", F("m3"), "--manifest-sha265", new string('0', 64)));
        Assert.False(Directory.Exists(F("m3")));
    }

    [Fact]
    public async Task V13_A_ledger_file_that_is_a_link_still_has_its_real_folder()
    {
        await using var w = await WorldAsync();
        var link = Path.Combine(w.Folder, "keys", "l.jsonl");
        try
        {
            File.CreateSymbolicLink(link, w.LedgerPath);
        }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is IOException or UnauthorizedAccessException)
        {
            return; // Windows allows links only with developer mode or as an administrator
        }

        Assert.Equal(2, (await TrailWorld.RunAsync("AuditLedger.Verifier", null, "--ledger-id", L, "--ledger", link, "--profile", "LOCAL", "--reports", Path.GetDirectoryName(w.LedgerPath)!)).Exit);
    }
}
