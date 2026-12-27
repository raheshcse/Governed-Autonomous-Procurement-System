using AuditLedger.Format;
using AuditLedger.Verifier;
using Microsoft.Data.Sqlite;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;

namespace Procurement.AuditTrail.Tests;

/// <summary>Phase 9: backup and restore, practised on real files. A restore must bring everything back, must never overwrite, and must never release a stop.</summary>
public class BackupTests
{
    private static string IdentityPath(TrailWorld w) => Path.ChangeExtension(GovernedHost.ProcurementPath(w), ".identity.db");

    private static BackupSource Source(TrailWorld w) => new()
    {
        ProcurementDatabase = GovernedHost.ProcurementPath(w), AuditDatabase = w.DatabasePath, IdentityDatabase = IdentityPath(w), CustodyFolder = Path.Combine(w.Folder, "custody"), CheckpointsFolder = Path.Combine(w.Folder, "checkpoints"), RegistryFile = w.RegistryPath,
        ReportsFolder = w.ReportsFolder, IncidentsFile = w.IncidentsPath,
    };

    private static async Task<(TrailWorld World, string Backup, BackupManifest Manifest)> WorldAsync()
    {
        var w = new TrailWorld();
        w.SetUpKeys();
        await using (var host = new GovernedHost(w))
        {
            await host.RunAsync();
            await host.RunAsync(GovernedHost.Body(costCentre: null));
        }

        await w.WitnessAsync();
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Full, authenticity: true).Overall);
        w.Incidents().Report("REG_UNAVAILABLE", "test", TrailWorld.LedgerId, "x");
        var backup = Path.Combine(w.Folder, "backup-1");
        return (w, backup, AuditBackup.Create(Source(w), backup, DateTimeOffset.UtcNow));
    }

    private static string Refused(Action action) => Assert.Throws<OperationRefusedException>(action).Code;

    private static void LoseEverything(TrailWorld w)
    {
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { "ledger", "custody", "checkpoints", "reports", "incidents", "db" })
        {
            if (Directory.Exists(Path.Combine(w.Folder, f)))
            {
                Directory.Delete(Path.Combine(w.Folder, f), true);
            }
        }

        File.Delete(w.RegistryPath);
    }

    private static void Release(TrailWorld w)
    {
        var log = w.Incidents();
        var id = log.Report("WRT_QUARANTINED", "operator", TrailWorld.LedgerId, "restore");
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        Thread.Sleep(20);
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        Assert.Equal("OPS_RECOVERY_NOT_AUTHORISED", Refused(() => new AuditOperations().LiftQuarantine(w.Custody, log, id)));
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        new AuditOperations().LiftQuarantine(w.Custody, log, id);
    }

    [Fact]
    public async Task The_accounts_and_their_events_come_back_too()
    {
        var (w, backup, manifest) = await WorldAsync();
        await using var _ = w;
        Assert.Contains(manifest.Items, i => i.Name == "databases/identity.db");
        LoseEverything(w);

        AuditBackup.Restore(backup, null, manifest.Digest(), keepExisting: false, DateTimeOffset.UtcNow);

        await using var c = new SqliteConnection($"Data Source={IdentityPath(w)};Pooling=False");
        await c.OpenAsync();
        await using var command = c.CreateCommand();
        command.CommandText = "SELECT (SELECT count(*) FROM AspNetUsers WHERE Role = 'Requester' AND PasswordHash IS NOT NULL) || '/' || (SELECT count(*) FROM SecurityEvents WHERE Type = 'ProcurementRunRequested')";
        Assert.Equal("1/2", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task After_losing_the_disk_everything_comes_back_and_work_goes_on_only_after_two_people_decided()
    {
        var (w, backup, manifest) = await WorldAsync();
        await using var _ = w;
        Assert.True(manifest.LedgerSound);
        var ledger = w.LedgerBytes;
        LoseEverything(w);

        var back = AuditBackup.Restore(backup, null, manifest.Digest(), keepExisting: false, DateTimeOffset.UtcNow);

        Assert.Equal((manifest.Items.Count, true), (back.Restored.Count, back.Quarantined));
        Assert.Equal(ledger, w.LedgerBytes);
        Assert.Equal(AuditBackup.RestoredReason, w.Custody.Quarantine()!.ReasonCode);
        await w.ExportAsync();
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Full, authenticity: true).Overall); // checkpoints, signatures, register and ledger still belong together
        await using (var host = new GovernedHost(w))
        {
            var answer = await host.RunAsync();
            Assert.Equal(("Allowed", "WRT_QUARANTINED"), (answer.Decision, answer.Audit("reasonCode")));
        }

        Release(w);

        await using (var host = new GovernedHost(w))
        {
            Assert.Equal("Persisted", (await host.RunAsync()).Persistence);
        }

        var late = await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);
        Assert.Equal((1, 1), (late.Attempted, late.Persisted));
        await w.WitnessAsync();
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Full, authenticity: true).Overall);
    }

    [Fact]
    public async Task What_happened_after_the_backup_is_noticed_when_newer_checkpoints_survived()
    {
        var (w, backup, manifest) = await WorldAsync();
        await using var _ = w;
        await w.DecideAsync(w.Writer());
        await w.WitnessAsync();
        SqliteConnection.ClearAllPools();
        foreach (var f in new[] { "ledger", "custody", "db" })
        {
            Directory.Delete(Path.Combine(w.Folder, f), true);
        }

        Assert.Equal("OPS_RESTORE_WOULD_OVERWRITE", Refused(() => AuditBackup.Restore(backup, null, manifest.Digest(), keepExisting: false, DateTimeOffset.UtcNow)));
        Assert.False(Directory.Exists(Path.Combine(w.Folder, "ledger"))); // refused before anything was written
        var checkpoints = File.ReadAllBytes(w.CheckpointsPath);
        AuditBackup.Restore(backup, null, manifest.Digest(), keepExisting: true, DateTimeOffset.UtcNow);

        Assert.Equal(checkpoints, File.ReadAllBytes(w.CheckpointsPath)); // the newer evidence stays
        Assert.NotEqual(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed).Overall);
        Assert.NotNull(w.Custody.Quarantine());
    }

    [Fact]
    public async Task A_restore_does_not_make_people_forget_a_stop_that_came_after_the_backup()
    {
        var (w, backup, manifest) = await WorldAsync();
        await using var _ = w;
        w.Custody.QuarantineByHand("FOUND_A_FORGERY", DateTimeOffset.UtcNow);
        LoseEverything(w);

        AuditBackup.Restore(backup, null, manifest.Digest(), keepExisting: false, DateTimeOffset.UtcNow);

        Assert.NotNull(w.Custody.Quarantine());
        Assert.Contains(AuditBackup.RestoredReason, File.ReadAllText(w.Custody.HistoryPath));
    }

    [Fact]
    public async Task A_restore_that_dies_after_any_file_never_leaves_a_ledger_that_can_be_written()
    {
        var (w, backup, manifest) = await WorldAsync();
        await using var _ = w;
        // A folder in the place of one file stops the restore there. Every file takes its turn.
        foreach (var item in manifest.Items)
        {
            LoseEverything(w);
            Directory.CreateDirectory(item.OriginalPath);
            Assert.ThrowsAny<Exception>(() => AuditBackup.Restore(backup, null, manifest.Digest(), keepExisting: false, DateTimeOffset.UtcNow));
            Directory.CreateDirectory(Path.Combine(w.Folder, "custody"));
            var whole = File.Exists(w.LedgerPath) && File.Exists(w.Custody.IdentityPath) && File.Exists(w.Custody.TipPath);
            Assert.True(!whole || w.Custody.Quarantine() is not null, item.Name);
            Directory.Delete(item.OriginalPath);
        }
    }

    [Fact]
    public async Task When_the_ledger_survived_a_restore_that_dies_has_already_placed_the_stop()
    {
        var (w, backup, manifest) = await WorldAsync();
        await using var _ = w;
        SqliteConnection.ClearAllPools();
        Directory.Delete(Path.Combine(w.Folder, "custody"), true);
        Directory.Delete(Path.Combine(w.Folder, "db"), true);
        Directory.CreateDirectory(w.DatabasePath); // the restore dies at the register, after the custody files

        Assert.ThrowsAny<Exception>(() => AuditBackup.Restore(backup, null, manifest.Digest(), keepExisting: true, DateTimeOffset.UtcNow));

        Assert.True(File.Exists(w.LedgerPath) && File.Exists(w.Custody.IdentityPath) && File.Exists(w.Custody.TipPath)); // everything a writer needs is there ...
        Assert.Equal(AuditBackup.RestoredReason, w.Custody.Quarantine()!.ReasonCode); // ... and so is the stop
    }

    [Fact]
    public async Task Into_a_new_folder_it_is_only_a_copy_to_look_at()
    {
        var (w, backup, manifest) = await WorldAsync();
        await using var _ = w;
        var before = w.LedgerBytes;
        var target = Path.Combine(w.Folder, "practice");

        var back = AuditBackup.Restore(backup, target, null, keepExisting: false, DateTimeOffset.UtcNow);

        Assert.True(back.Quarantined); // also there: the folder could be taken for a live one
        Assert.NotNull(new LedgerCustody(Path.Combine(target, "custody")).Quarantine());
        Assert.Null(w.Custody.Quarantine()); // the live system is not touched
        Assert.Equal(before, File.ReadAllBytes(Path.Combine(target, "ledger", "audit.jsonl")));
        Assert.Equal("OPS_RESTORE_FOLDER_NOT_EMPTY", Refused(() => AuditBackup.Restore(backup, target, null, keepExisting: false, DateTimeOffset.UtcNow)));
        Assert.Equal("OPS_RESTORE_FOLDER_NOT_EMPTY", Refused(() => AuditBackup.Restore(backup, target, null, keepExisting: true, DateTimeOffset.UtcNow)));
        Assert.Equal("OPS_MANIFEST_SHA256_NEEDED", Refused(() => AuditBackup.Restore(backup, null, null, keepExisting: false, DateTimeOffset.UtcNow)));
        Assert.Equal(manifest.Items.Count, back.Restored.Count);
    }

    [Theory]
    [InlineData("byte changed", "OPS_BACKUP_NOT_INTACT")]
    [InlineData("file missing", "OPS_BACKUP_NOT_INTACT")]
    [InlineData("file added", "OPS_BACKUP_NOT_INTACT")]
    [InlineData("no manifest", "OPS_BACKUP_NOT_INTACT")]
    [InlineData("changed together with the manifest", "OPS_BACKUP_MANIFEST_DIFFERS")]
    [InlineData("name leads out of the folder", "OPS_BACKUP_NOT_INTACT")]
    public async Task A_changed_backup_is_refused(string change, string code)
    {
        var (w, backup, manifest) = await WorldAsync();
        await using var _ = w;
        AuditBackup.Verify(backup, manifest.Digest());
        var ledger = Path.Combine(backup, "ledger", "audit.jsonl");
        var path = Path.Combine(backup, BackupManifest.FileName);
        void Rewrite(Func<BackupItem, BackupItem> f) => File.WriteAllText(path, (manifest with { Items = manifest.Items.Select(f).ToList() }).ToJson());
        switch (change)
        {
            case "byte changed": var b = File.ReadAllBytes(ledger); b[100] ^= 1; File.WriteAllBytes(ledger, b); break;
            case "file missing": File.Delete(ledger); break;
            case "file added": File.WriteAllText(Path.Combine(backup, "ledger", "more.txt"), "x"); break;
            case "no manifest": File.Delete(path); break;
            case "changed together with the manifest": Rewrite(i => i.Name.StartsWith("ledger/", StringComparison.Ordinal) ? i with { OriginalPath = "/somewhere/else" } : i); break;
            default:
                File.Copy(ledger, Path.Combine(w.Folder, "outside"));
                Rewrite(i => i.Name.StartsWith("ledger/", StringComparison.Ordinal) ? i with { Name = "ledger/../../outside" } : i);
                break;
        }

        Assert.Equal(code, Refused(() => AuditBackup.Verify(backup, change == "changed together with the manifest" ? manifest.Digest() : null)));
        Assert.Equal(code, Refused(() => AuditBackup.Restore(backup, Path.Combine(w.Folder, "x"), change == "changed together with the manifest" ? manifest.Digest() : null, false, DateTimeOffset.UtcNow)));
        Assert.False(Directory.Exists(Path.Combine(w.Folder, "x")));
    }

    [Fact]
    public async Task A_backup_during_work_is_consistent_and_no_decision_is_lost_or_changed()
    {
        await using var w = new TrailWorld();
        await using var host = new GovernedHost(w);
        await host.RunAsync();
        using var stop = new CancellationTokenSource();
        var work = Enumerable.Range(0, 3).Select(async _ =>
        {
            var answers = new List<Governed>();
            while (!stop.IsCancellationRequested)
            {
                answers.Add(await host.RunAsync());
            }

            return answers;
        }).ToList();

        var backups = new List<string>();
        for (var i = 0; i < 5; i++)
        {
            await Task.Delay(100);
            backups.Add(Path.Combine(w.Folder, "b" + i));
            AuditBackup.Create(new BackupSource { AuditDatabase = w.DatabasePath, CustodyFolder = Path.Combine(w.Folder, "custody"), ProcurementDatabase = GovernedHost.ProcurementPath(w) }, backups[^1], DateTimeOffset.UtcNow);
        }

        stop.Cancel();
        var all = (await Task.WhenAll(work)).SelectMany(a => a).ToList();
        Assert.All(all, a => Assert.Equal("Allowed", a.Decision));
        foreach (var b in backups)
        {
            Assert.True(AuditBackup.Verify(b, null).LedgerSound);
            var scan = LedgerScan.Read(File.ReadAllBytes(Path.Combine(b, "ledger", "audit.jsonl")));
            var complete = scan.Records.GroupBy(r => r.DecisionId!).Where(g => g.Count() == 7).Select(g => g.Key).ToHashSet();
            Assert.All(Persisted(Path.Combine(b, "databases", "governance-audit.db")), id => Assert.Contains(id, complete)); // the register never says more than the ledger beside it
        }
    }

    private static List<string> Persisted(string database)
    {
        using var c = new SqliteConnection($"Data Source={database};Mode=ReadOnly;Pooling=False");
        c.Open();
        using var command = c.CreateCommand();
        command.CommandText = "SELECT GovernanceDecisionId FROM GovernanceDecisionRecords WHERE LatestPersistenceStatus='Persisted'";
        using var r = command.ExecuteReader();
        var list = new List<string>();
        while (r.Read())
        {
            list.Add(r.GetString(0));
        }

        return list;
    }

    [Fact]
    public async Task A_damaged_ledger_is_kept_as_evidence_and_said_to_be_damaged()
    {
        var (w, _, _) = await WorldAsync();
        await using var __ = w;
        w.WriteLines(w.Lines().Take(9)); // the end was cut off
        var backup = Path.Combine(w.Folder, "backup-2");

        var manifest = AuditBackup.Create(Source(w), backup, DateTimeOffset.UtcNow);

        Assert.False(manifest.LedgerSound);
        Assert.Equal(w.LedgerBytes, File.ReadAllBytes(Path.Combine(backup, "ledger", "audit.jsonl")));
        LoseEverything(w);
        AuditBackup.Restore(backup, null, manifest.Digest(), false, DateTimeOffset.UtcNow);
        Assert.True(w.Custody.Quarantine()!.LedgerDamaged); // only a successor is possible
    }

    [Fact]
    public async Task Bad_sources_are_refused_and_no_private_key_is_copied()
    {
        var (w, backup, _) = await WorldAsync();
        await using var __ = w;
        var now = DateTimeOffset.UtcNow;
        Assert.Equal("OPS_BACKUP_FOLDER_NOT_EMPTY", Refused(() => AuditBackup.Create(Source(w), backup, now)));
        Assert.Equal("OPS_BACKUP_SOURCE_MISSING", Refused(() => AuditBackup.Create(new BackupSource { AuditDatabase = Path.Combine(w.Folder, "no.db") }, Path.Combine(w.Folder, "b2"), now)));
        Assert.False(File.Exists(Path.Combine(w.Folder, "no.db")));
        File.Copy(TrailWorld.KeyFile("writer"), Path.Combine(w.Folder, "checkpoints", "writer.key"));
        Assert.Equal("OPS_PRIVATE_KEY_IN_BACKUP", Refused(() => AuditBackup.Create(Source(w), Path.Combine(w.Folder, "b3"), now)));
        Assert.Equal("OPS_BACKUP_NOT_INTACT", Refused(() => AuditBackup.Verify(Path.Combine(w.Folder, "b3"), null))); // unfinished = not a backup
    }

    [Fact]
    public async Task The_operator_tool_does_the_whole_round()
    {
        var (w, _, _) = await WorldAsync();
        await using var __ = w;
        string F(string name) => Path.Combine(w.Folder, name);
        Task<(int Exit, string Output)> Ops(params string[] a) => TrailWorld.RunAsync("Procurement.AuditOps", null, a);

        var made = await Ops("backup", "--out", F("cli"), "--procurement-db", GovernedHost.ProcurementPath(w), "--audit-db", w.DatabasePath, "--custody", F("custody"), "--checkpoints-folder", F("checkpoints"), "--registry", w.RegistryPath, "--reports", w.ReportsFolder, "--log", w.IncidentsPath);
        Assert.True(made.Exit == 0, made.Output);
        var sha = System.Text.RegularExpressions.Regex.Match(made.Output, "Manifest SHA-256: ([0-9a-f]{64})").Groups[1].Value;
        Assert.Equal(0, (await Ops("verify-backup", "--backup", F("cli"), "--manifest-sha256", sha)).Exit);
        Assert.Equal(30, (await Ops("verify-backup", "--backup", F("cli"), "--manifest-sha256", new string('0', 64))).Exit);
        Assert.Equal(2, (await Ops("backup", "--out", F("cli2"), "--custdoy", F("custody"), "--audit-db", w.DatabasePath)).Exit); // a typing mistake is not a smaller backup
        Assert.Equal(2, (await Ops("restore", "--backup", F("cli"))).Exit);
        Assert.Equal(30, (await Ops("restore", "--backup", F("cli"), "--to-original", "yes", "--manifest-sha256", sha)).Exit);
        LoseEverything(w);
        var back = await Ops("restore", "--backup", F("cli"), "--to-original", "yes", "--manifest-sha256", sha);
        Assert.True(back.Exit == 0, back.Output);
        Assert.Contains("under quarantine", back.Output);
        var status = await Ops("status", "--custody", F("custody"), "--audit-db", w.DatabasePath);
        Assert.Contains("RESTORED_FROM_BACKUP", status.Output);
        Assert.Contains("Register: 2 decision(s). Not in the ledger: 0.", status.Output);
    }
}
