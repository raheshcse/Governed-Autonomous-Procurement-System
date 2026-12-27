using System.Diagnostics;
using System.Text;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;
using Xunit.Abstractions;

namespace Procurement.AuditTrail.Tests;

/// <summary>The writer's shortcut for large ledgers must never change an answer, and the recovery steps added on 2026-12-26 must never hide or lose anything.</summary>
[Collection(LargeLedgerCollection.Name)]
public class GrowthAndRecoveryTests(ITestOutputHelper output)
{
    // ---------- the shortcut gives the same answer as the strict check ----------

    private static void SameAsStrict(LedgerCheck check, string path)
    {
        var strict = LedgerScan.Read(File.ReadAllBytes(path));
        Assert.Equal(strict.IsEmpty || strict.IsClean, check.IsClean);
        Assert.Equal((strict.FirstError?.Code, strict.FirstError?.Line), (check.FirstError?.Code, check.FirstError?.Line));
        Assert.Equal((strict.SizeBytes, strict.Sha256), (check.SizeBytes, check.Sha256));
    }

    [Fact]
    public async Task Any_changed_byte_in_the_part_that_was_checked_before_is_found()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(2);
        var good = w.LedgerBytes;
        var ledger = new VerifiedLedger();
        for (var at = 0; at < good.Length; at += 41)
        {
            File.WriteAllBytes(w.LedgerPath, good);
            Assert.True(ledger.Check(w.LedgerPath).IsClean);
            var bad = (byte[])good.Clone();
            bad[at] ^= 1;
            File.WriteAllBytes(w.LedgerPath, bad);

            SameAsStrict(ledger.Check(w.LedgerPath), w.LedgerPath);
        }
    }

    public static TheoryData<string> Changes => ["one line removed", "end cut", "half a line added", "empty line added", "last line repeated", "mark in front of new line", "two lines swapped", "emptied", "everything new and sound", "one good decision added"];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task After_any_kind_of_change_the_answer_is_that_of_the_strict_check(string change)
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(3);
        var all = w.Lines();
        w.WriteLines(all[..14]);
        var ledger = new VerifiedLedger();
        Assert.True(ledger.Check(w.LedgerPath).IsClean);
        var lines = all[..14];
        switch (change)
        {
            case "one line removed": w.WriteLines(lines.Where((_, i) => i != 5)); break;
            case "end cut": w.WriteLines(lines[..7]); break;
            case "half a line added": File.AppendAllText(w.LedgerPath, all[14][..60]); break;
            case "empty line added": File.AppendAllText(w.LedgerPath, "\n"); break;
            case "last line repeated": File.AppendAllText(w.LedgerPath, lines[^1] + "\n"); break;
            case "mark in front of new line": File.WriteAllBytes(w.LedgerPath, [.. w.LedgerBytes, 0xEF, 0xBB, 0xBF, .. Encoding.UTF8.GetBytes(all[14] + "\n")]); break;
            case "two lines swapped": (lines[3], lines[4]) = (lines[4], lines[3]); w.WriteLines(lines); break;
            case "emptied": File.WriteAllBytes(w.LedgerPath, []); break;
            case "everything new and sound": w.RewriteWholeChain(2, p => p["passed"] = false); break;
            default: w.WriteLines(all); break;
        }

        var end = LedgerScan.Read(Encoding.UTF8.GetBytes(string.Concat(all[..14].Select(l => l + "\n")))).Tip!;
        SameAsStrict(ledger.Check(w.LedgerPath), w.LedgerPath);
        SameAsStrict(ledger.Check(w.LedgerPath), w.LedgerPath); // and asking again does not make it better
        var strict = w.Scan();
        Assert.Equal(strict.IsClean ? strict.Records.Count : 0, ledger.Count); // nothing of the old content is remembered
        var tip = new KnownTip(TrailWorld.LedgerId, end.Sequence, end.EntryHash, 0);
        Assert.Equal(strict.IsClean && GovernanceAuditLedgerWriter.TipFits(tip, strict), ledger.TipFits(tip));
    }

    [Theory]
    [InlineData("\"passed\": true", "\"passed\": null")] // still a readable line, but no longer the one that was checked
    [InlineData("\"passed\"", "\"passed ")]
    public async Task Records_that_change_between_the_check_and_the_reading_are_not_used(string from, string to)
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        var ledger = new VerifiedLedger();
        Assert.True(ledger.Check(w.LedgerPath).IsClean);
        var id = w.Scan().Records[0].DecisionId!;
        Assert.Contains(from, w.Lines()[0], StringComparison.Ordinal);
        w.WriteLines(w.Lines().Select((l, i) => i == 0 ? l.Replace(from, to, StringComparison.Ordinal) : l));

        Assert.Null(ledger.RecordsOf(id));
    }

    [Fact]
    public async Task A_new_line_that_reuses_an_old_entry_id_is_found_although_its_chain_is_correct()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        var ledger = new VerifiedLedger();
        Assert.True(ledger.Check(w.LedgerPath).IsClean);
        var last = StrictJson.ParseObject(Encoding.UTF8.GetBytes(w.Lines()[^1]));
        (last["entry_id"], last["sequence"], last["prev_hash"]) = (w.Scan().Records[0].EntryId, 7L, last["entry_hash"]);
        last.Remove("entry_hash");
        last["entry_hash"] = CanonicalJson.Hash(last);
        File.AppendAllText(w.LedgerPath, CanonicalJson.Text(last) + "\n");

        var check = ledger.Check(w.LedgerPath);

        Assert.Equal(Codes.EntryIdDuplicate, check.FirstError?.Code);
        SameAsStrict(check, w.LedgerPath);
    }

    [Fact]
    public async Task Old_records_are_parsed_once_and_new_ones_are_still_checked()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        var ledger = new VerifiedLedger();
        for (var i = 0; i < 5; i++)
        {
            Assert.True(ledger.Check(w.LedgerPath).IsClean);
            Assert.Equal(w.Scan().Tip!.EntryHash, ledger.Tip!.EntryHash);
            Assert.Equal((i + 1) * 7, ledger.Count);
            await w.DecideManyAsync(1);
        }

        Assert.Equal(1, ledger.FullChecks);
        var id = w.Scan().Records[8].DecisionId!;
        Assert.Equal(w.Scan().Records.Where(r => r.DecisionId == id).Select(r => r.EntryHash), ledger.RecordsOf(id)!.Select(r => r.EntryHash));
        Assert.Empty(ledger.RecordsOf("unknown")!);
    }

    [Fact]
    public async Task A_running_writer_notices_damage_to_records_it_checked_itself_before()
    {
        await using var w = new TrailWorld();
        await using var writer = w.Writer();
        Assert.Equal(LedgerPersistenceStatus.Persisted, (await w.DecideAsync(writer)).Status.Persistence);
        w.RewriteWholeChain(2, p => p["passed"] = false); // a sound chain, but not the one that was written
        var before = w.LedgerBytes;

        var (status, _) = await w.DecideAsync(writer);

        Assert.Equal(AuditReasonCodes.LedgerVerifyFailed, status.ReasonCode);
        Assert.Equal(before, w.LedgerBytes);
        Assert.True(w.Custody.Quarantine()!.LedgerDamaged);
    }

    [Fact]
    public async Task A_running_writer_still_finds_an_earlier_write_of_the_same_decision()
    {
        await using var w = new TrailWorld();
        await using var writer = w.Writer(new LedgerWriterTests.Broken { At = 4, Before = (_, _) => throw new IOException("disk") });
        var (status, id) = await w.DecideAsync(writer);
        Assert.Equal(LedgerPersistenceStatus.Partial, status.Persistence);

        await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), writer, TimeSpan.Zero);

        Assert.Equal(LedgerPersistenceStatus.Persisted, await w.StoredStatusAsync(id));
        Assert.Equal(7, w.Scan().Records.Count);
    }

    [Fact]
    public async Task Warming_up_writes_nothing_and_leaves_damage_for_the_real_write_to_report()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        w.WriteLines(w.Lines()[..6]);
        var before = w.LedgerBytes;
        await using (var writer = w.Writer())
        {
            writer.WarmUp();
            for (var i = 0; i < 300 && writer.FullChecks == 0; i++)
            {
                await Task.Delay(50);
            }

            Assert.Equal(1, writer.FullChecks); // it really read the ledger
            Assert.Null(w.Custody.Quarantine());
            Assert.Equal(AuditReasonCodes.LedgerVerifyFailed, (await w.DecideAsync(writer)).Status.ReasonCode);
        }

        Assert.Equal(before, w.LedgerBytes);
        Assert.NotNull(w.Custody.Quarantine());
    }

    [Theory]
    [InlineData(5_000)]
    [InlineData(10_000)]
    public async Task Default_time_limits_are_enough_for_a_large_ledger(int decisions)
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        CatalogueGapTests.Grow(w, decisions);
        var options = w.Options(o => (o.AttemptLimit, o.GateLimit) = (new AuditLedgerOptions().AttemptLimit, new AuditLedgerOptions().GateLimit));
        await using var writer = new GovernanceAuditLedgerWriter(options, w.Register());
        writer.WarmUp();
        await writer.WriteAsync(await RegisteredAsync(w)); // waits until the warm-up is over; its own result does not matter here

        var times = new List<long>();
        for (var i = 0; i < 10; i++)
        {
            var clock = Stopwatch.StartNew();
            var (status, _) = await w.DecideAsync(writer, total: TimeSpan.FromSeconds(2));
            times.Add(clock.ElapsedMilliseconds);
            output.WriteLine($"{status.Persistence} {status.ReasonCode} {clock.ElapsedMilliseconds} ms");
        }

        output.WriteLine($"{decisions} decisions, {new FileInfo(w.LedgerPath).Length / 1024 / 1024} MB, median {times.Order().ElementAt(5)} ms");
        Assert.True(w.Scan().IsClean);
        Assert.InRange(times.Order().ElementAt(5), 0, 1900);
    }

    [Fact]
    public async Task A_burst_of_fifty_decisions_on_a_large_ledger_loses_nothing()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        CatalogueGapTests.Grow(w, 5_000);
        var limits = new AuditLedgerOptions();
        await using var writer = new GovernanceAuditLedgerWriter(w.Options(o => (o.AttemptLimit, o.GateLimit) = (limits.AttemptLimit, limits.GateLimit)), w.Register());
        writer.WarmUp();
        await writer.WriteAsync(await RegisteredAsync(w));
        var clock = Stopwatch.StartNew();

        var answers = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => Task.Run(() => w.DecideAsync(writer, total: TimeSpan.FromSeconds(2)))));

        output.WriteLine($"answers after {clock.ElapsedMilliseconds} ms: " + string.Join(", ", answers.GroupBy(a => $"{a.Status.Register}/{a.Status.Persistence}/{a.Status.ReasonCode}").Select(g => $"{g.Count()} {g.Key}")));
        var expected = answers.Select(a => a.Id).ToHashSet(StringComparer.Ordinal);
        IReadOnlyList<GovernanceDecisionRecord> rows = [];
        for (var i = 0; i < 1200 && rows.Count(r => expected.Contains(r.GovernanceDecisionId) && r.LatestPersistenceStatus is not LedgerPersistenceStatus.AttemptPending) < 50; i++)
        {
            await Task.Delay(100);
            rows = await w.Register().ListAsync(CancellationToken.None);
        }

        var mine = rows.Where(r => expected.Contains(r.GovernanceDecisionId)).ToList();
        output.WriteLine($"settled after {clock.ElapsedMilliseconds} ms: " + string.Join(", ", mine.GroupBy(r => $"{r.LatestPersistenceStatus}/{r.LastReasonCode}").Select(g => $"{g.Count()} {g.Key}")));
        Assert.Equal(50, mine.Count); // every decision has its register row
        Assert.All(answers.Where(a => a.Status.Persistence == LedgerPersistenceStatus.Persisted), a => Assert.Equal(LedgerPersistenceStatus.Persisted, mine.Single(r => r.GovernanceDecisionId == a.Id).LatestPersistenceStatus));
        var inLedger = w.Scan().Records.GroupBy(r => r.DecisionId!).Where(g => expected.Contains(g.Key)).ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
        Assert.All(mine.Where(r => r.LatestPersistenceStatus == LedgerPersistenceStatus.Persisted), r => Assert.Equal(7, inLedger[r.GovernanceDecisionId]));

        await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), writer, TimeSpan.Zero); // what was refused for lack of time is written later
        Assert.All((await w.Register().ListAsync(CancellationToken.None)).Where(r => expected.Contains(r.GovernanceDecisionId)), r => Assert.Equal(LedgerPersistenceStatus.Persisted, r.LatestPersistenceStatus));
        Assert.True(w.Scan().IsClean);
    }

    internal static async Task<RegisteredDecision> RegisteredAsync(TrailWorld w)
    {
        var (_, id) = await w.DecideAsync(writer: null);
        return RegisteredDecision.From(await w.Register().UpdateStatusAsync(id, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))!;
    }

    [Fact]
    public async Task A_ledger_above_the_size_limit_is_refused_with_certainty_and_never_called_valid()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        using (var stream = new FileStream(w.LedgerPath, FileMode.Open, FileAccess.Write))
        {
            stream.SetLength(new LedgerScanLimits().MaxFileBytes + 1);
        }

        var (status, _) = await w.DecideAsync(w.Writer());

        Assert.Equal((LedgerPersistenceStatus.NotPersisted, AuditReasonCodes.LedgerUnreadable), (status.Persistence, status.ReasonCode));
        Assert.Equal(VerificationStatus.Unavailable, w.Verify(VerificationProfile.Local, save: false).Overall);
    }

    // ---------- a half-written last line ----------

    [Fact]
    public async Task A_half_written_incident_line_is_kept_aside_and_the_log_works_again()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        var log = w.Incidents();
        var id = log.Report("CHAIN_HASH_MISMATCH", "v", TrailWorld.LedgerId, "x");
        var complete = File.ReadAllBytes(w.IncidentsPath);
        File.AppendAllText(w.IncidentsPath, "{\"body\":{\"at\":\"2026");
        Assert.Throws<StrictFormatException>(() => log.Report("CHAIN_HASH_MISMATCH", "v", TrailWorld.LedgerId, "y"));

        var recorded = new AuditOperations().SetAsideTornLine(log, null);

        Assert.True(File.ReadAllBytes(w.IncidentsPath).AsSpan().StartsWith(complete)); // every complete line is unchanged
        var kept = Assert.Single(Directory.GetFiles(Path.GetDirectoryName(w.IncidentsPath)!, "*.torn-*"));
        Assert.Equal("{\"body\":{\"at\":\"2026", File.ReadAllText(kept));
        Assert.Contains(Hashing.Sha256Hex(File.ReadAllBytes(kept)), log.Find(recorded)!.Evidence);
        Assert.Empty(log.Read().Problems);
        Assert.Equal(IncidentState.Open, log.Find(id)!.State);
        log.Report("CHAIN_HASH_MISMATCH", "v", TrailWorld.LedgerId, "y");
        Assert.Equal(2, log.Find(id)!.Occurrences);
    }

    [Theory]
    [InlineData("nothing torn", "EVD_NO_TORN_LINE")]
    [InlineData("a confirmed event is torn", "EVD_STORE_NOT_SOUND")]
    [InlineData("an older line is changed", "EVD_STORE_NOT_SOUND")]
    [InlineData("the head file is gone", "EVD_STORE_NOT_SOUND")]
    [InlineData("a complete line is not readable", "SIG_METADATA_INVALID")]
    public async Task Setting_aside_is_refused_when_it_could_hide_something(string what, string refusal)
    {
        await using var w = new TrailWorld();
        var log = w.Incidents();
        w.SetUpKeys();
        log.Report("CHAIN_HASH_MISMATCH", "v", TrailWorld.LedgerId, "x");
        log.Report("CHAIN_HASH_MISMATCH", "v", TrailWorld.LedgerId, "y");
        var lines = File.ReadAllLines(w.IncidentsPath);
        File.WriteAllText(w.IncidentsPath, what switch
        {
            "nothing torn" => string.Join('\n', lines) + "\n",
            "a confirmed event is torn" => lines[0] + "\n" + lines[1][..^5],
            "an older line is changed" => lines[0].Replace("\"x\"", "\"z\"") + "\n" + lines[1] + "\n{\"half",
            "a complete line is not readable" => lines[0] + "\n{}\n{\"half",
            _ => string.Join('\n', lines) + "\n{\"half",
        });
        if (what == "the head file is gone")
        {
            File.Delete(w.IncidentsPath + ".head");
        }

        var before = File.ReadAllBytes(w.IncidentsPath);

        Assert.Equal(refusal, Assert.Throws<OperationRefusedException>(() => new AuditOperations().SetAsideTornLine(log, null)).Code);
        Assert.Equal(before, File.ReadAllBytes(w.IncidentsPath));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(w.IncidentsPath)!, "*.torn-*"));
    }

    [Fact]
    public async Task A_half_written_checkpoint_stops_the_verifier_until_it_is_set_aside_and_cutting_a_real_one_is_still_noticed()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed).Overall);
        File.AppendAllText(w.CheckpointsPath, "{\"body\"");
        Assert.NotEqual(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed).Overall);

        new AuditOperations().SetAsideTornLine(w.Incidents(), w.CheckpointsPath);
        Assert.Equal(VerificationStatus.Valid, w.Verify(VerificationProfile.Checkpointed).Overall);

        var lines = File.ReadAllLines(w.CheckpointsPath);
        File.WriteAllText(w.CheckpointsPath, lines[0] + "\n" + lines[1][..^9]); // somebody cuts a checkpoint the verifier has already seen
        new AuditOperations().SetAsideTornLine(w.Incidents(), w.CheckpointsPath);
        Assert.Equal(VerificationStatus.CheckpointMismatch, w.Verify(VerificationProfile.Checkpointed).Overall);
    }

    // ---------- smaller ones ----------

    [Fact]
    public async Task The_writer_follows_the_newest_numbered_report_when_the_copy_is_old()
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        await w.WitnessAsync(signed: false);
        w.Verify(VerificationProfile.Checkpointed);
        var old = w.LatestReport;
        var good = w.LedgerBytes;
        w.RewriteWholeChain(1, p => p["passed"] = false);
        Assert.True(w.Verify(VerificationProfile.Checkpointed).BlocksAppend);
        File.WriteAllBytes(ReportStore.LatestPath(w.ReportsFolder), old); // the verifier died before it could replace the copy
        File.WriteAllBytes(w.LedgerPath, good);

        var (status, _) = await w.DecideAsync(w.Writer(change: o => o.VerifierReportPath = ReportStore.LatestPath(w.ReportsFolder)));

        Assert.Equal(AuditReasonCodes.VerifierReportBlocks, status.ReasonCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_ledger_that_was_never_used_can_be_released_but_not_when_its_file_is_gone(bool gone)
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        w.Custody.QuarantineByHand("OPERATOR_STOP", DateTimeOffset.UtcNow);
        var log = w.Incidents();
        var id = log.Report("WRT_DUPLICATE_DECISION", "test", TrailWorld.LedgerId, "x");
        AuditOperations.LinkQuarantine(w.Custody, log, id);
        await Task.Delay(5);
        w.Decide(log, id, ReviewAction.Acknowledge, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "alice");
        w.Decide(log, id, ReviewAction.AuthoriseRecovery, "bob");
        if (gone)
        {
            File.Delete(w.LedgerPath);
            Assert.Equal("OPS_LEDGER_NEEDS_SUCCESSOR", Assert.Throws<OperationRefusedException>(() => new AuditOperations().LiftQuarantine(w.Custody, log, id)).Code);
            return;
        }

        new AuditOperations().LiftQuarantine(w.Custody, log, id);

        Assert.Equal(LedgerPersistenceStatus.Persisted, (await w.DecideAsync(w.Writer())).Status.Persistence);
    }
}
