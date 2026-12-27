using System.Diagnostics;
using System.Text;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Microsoft.EntityFrameworkCore;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Xunit.Abstractions;

namespace Procurement.AuditTrail.Tests;

/// <summary>Rows of the Phase 1B test catalogue that need several processes, many repeats, or a large file: T3-04, T3-08, T3-12, T3-18, T3-23, T3-36, T4-16, T4-20.</summary>
[Collection(LargeLedgerCollection.Name)]
public class CatalogueGapTests(ITestOutputHelper output)
{
    private static async Task RegisterManyAsync(TrailWorld w, int count)
    {
        for (var i = 0; i < count; i++)
        {
            await w.DecideAsync(writer: null);
        }

        await using var db = w.Contexts().CreateDbContext();
        await db.Database.ExecuteSqlRawAsync("UPDATE GovernanceDecisionRecords SET LastUpdatedAt = '2026-01-01 00:00:00+00:00'");
    }

    private static string[] CompleteLate(TrailWorld w) => ["complete-late", "--audit-db", w.DatabasePath, "--custody", Path.Combine(w.Folder, "custody"), "--ledger", w.LedgerPath];

    [Fact]
    public async Task T3_04_Several_processes_writing_at_once_never_mix_or_repeat_a_decision()
    {
        await using var w = new TrailWorld();
        await RegisterManyAsync(w, 40);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => TrailWorld.RunAsync("Procurement.AuditOps", null, CompleteLate(w))));

        Assert.All(results, r => Assert.True(r.Exit is 0 or 32, r.Output)); // 32: one process met a busy gate or register and stopped, which is allowed
        var late = await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);
        Assert.Equal(late.Attempted, late.Persisted);
        var scan = w.Scan();
        Assert.True(scan.IsClean, scan.FirstError?.Code);
        Assert.Equal(280, scan.Records.Count);
        Assert.All(scan.Records.GroupBy(r => r.DecisionId), g => Assert.Equal(7, g.Select(r => AuditContract.RoleOf(r.Payload)).Distinct().Count()));
        Assert.Null(w.Custody.Quarantine());
    }

    [Fact]
    public async Task T3_08_Killed_at_many_different_moments_the_file_is_always_whole_records_or_one_cut_line_and_nothing_false_is_claimed()
    {
        await using var w = new TrailWorld();
        await RegisterManyAsync(w, 60);
        var random = new Random(8);
        var kills = 0;
        var longestWait = TimeSpan.Zero;
        for (var round = 0; round < 12; round++)
        {
            var before = w.LedgerBytes;
            using (var process = TrailWorld.Start("Procurement.AuditOps", null, CompleteLate(w)))
            {
                var target = before.LongLength + random.Next(1, 9000);
                if (await w.KillWhenLedgerReachesAsync(process, target, TimeSpan.FromSeconds(60)))
                {
                    kills++;
                }

                await process.WaitForExitAsync();
            }

            var wait = await w.WaitUntilNoWriterAsync();
            longestWait = wait > longestWait ? wait : longestWait;

            Assert.True(w.LedgerBytes.AsSpan().StartsWith(before), "Bytes that were already there changed.");
            var scan = w.Scan();
            if (!scan.IsClean)
            {
                Assert.All(scan.Findings, f => Assert.Contains(f.Code, new[] { Codes.FinalNewlineMissing, Codes.LineTruncated })); // one cut last line at most
                return; // from here only people may go on, which other tests cover
            }

            foreach (var row in (await w.Register().ListAsync(CancellationToken.None)).Where(r => r.LatestPersistenceStatus == LedgerPersistenceStatus.Persisted))
            {
                Assert.Equal(7, scan.Records.Count(r => r.DecisionId == row.GovernanceDecisionId));
            }

            await using var db = w.Contexts().CreateDbContext();
            await db.Database.ExecuteSqlRawAsync("UPDATE GovernanceDecisionRecords SET LastUpdatedAt = '2026-01-01 00:00:00+00:00'"); // let the next round pick up the interrupted one
        }

        output.WriteLine($"kills: {kills}, longest wait for the file after a kill: {longestWait.TotalMilliseconds:0} ms");
        Assert.True(kills >= 6, $"Only {kills} rounds were really killed.");
        var late = await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);
        Assert.Equal(late.Attempted, late.Persisted);
        Assert.Equal(420, w.Scan().Records.Count);
        Assert.True(w.Scan().IsClean);
    }

    [Fact]
    public async Task T3_12_One_wrong_byte_in_the_new_line_is_noticed_before_the_next_append()
    {
        await using var w = new TrailWorld();
        var appender = new LedgerWriterTests.Broken
        {
            At = 3,
            After = p =>
            {
                var bytes = File.ReadAllBytes(p);
                var at = Encoding.UTF8.GetString(bytes).LastIndexOf("\"conditionOrder\": 3", StringComparison.Ordinal) + 18;
                bytes[at] = (byte)'4';
                File.WriteAllBytes(p, bytes);
            },
        };

        var (status, _) = await w.DecideAsync(w.Writer(appender));

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.Equal(3, w.Lines().Length); // no fourth append
        Assert.True(w.Custody.Quarantine()!.LedgerDamaged);
    }

    [Fact]
    public async Task T3_18_When_the_time_is_up_before_the_first_append_nothing_is_written_and_the_answer_is_certain()
    {
        await using var w = new TrailWorld();

        var (status, _) = await w.DecideAsync(w.Writer(change: o => o.AttemptLimit = TimeSpan.Zero));

        Assert.Equal((LedgerPersistenceStatus.NotPersisted, AuditReasonCodes.VerifyTimeout), (status.Persistence, status.ReasonCode));
        Assert.Empty(w.LedgerBytes);
        Assert.Null(w.Custody.Quarantine());
    }

    /// <summary>The real register, except that saving a final result fails.</summary>
    private sealed class CannotFinish(IGovernanceDecisionRegister inner) : IGovernanceDecisionRegister
    {
        public Task<RegisterResult> RecordAsync(GovernanceDecisionRecord r, CancellationToken ct) => inner.RecordAsync(r, ct);

        public Task<RegisterResult> UpdateStatusAsync(string id, LedgerPersistenceStatus expected, LedgerPersistenceStatus next, string? reason, CancellationToken ct) =>
            next == LedgerPersistenceStatus.AttemptPending ? inner.UpdateStatusAsync(id, expected, next, reason, ct) : Task.FromResult(new RegisterResult(RegisterOutcome.Unavailable, null, AuditReasonCodes.RegisterUnavailable));

        public Task<GovernanceDecisionRecord?> FindAsync(string id, CancellationToken ct) => inner.FindAsync(id, ct);
    }

    [Fact]
    public async Task T3_23_A_good_ledger_write_whose_result_cannot_be_saved_is_Unconfirmed_and_put_right_later_without_a_second_write()
    {
        await using var w = new TrailWorld();
        var decision = await Api.Tests.GovernanceAudit.Decisions.EvaluateAsync();
        var id = Guid.NewGuid().ToString("D");
        var recorder = new Api.GovernanceAudit.GovernanceAuditRecorder(new CannotFinish(w.Register()), new Api.GovernanceAudit.GovernanceAuditOptions { TotalLimit = TimeSpan.FromSeconds(10), RegisterLimit = TimeSpan.FromSeconds(8) }, new Governance.Policies.GovernancePolicyOptions(), w.Writer());

        var status = await recorder.RecordAsync(new Api.GovernanceAudit.GovernanceAuditInput(id, decision.RunId, decision));

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.Equal(LedgerPersistenceStatus.AttemptPending, await w.StoredStatusAsync(id));
        var written = w.LedgerBytes;
        Assert.Equal(7, w.Scan().Records.Count);
        await new AuditOperations().CompleteLateAsync(w.Register(), w.Register(), w.Writer(), TimeSpan.Zero);
        Assert.Equal(LedgerPersistenceStatus.Persisted, await w.StoredStatusAsync(id));
        Assert.Equal(written, w.LedgerBytes);
    }

    /// <summary>Copies one real decision many times with new ids and a freshly calculated chain, so a large sound ledger can be made quickly.</summary>
    internal static void Grow(TrailWorld w, int decisions)
    {
        var template = w.Lines().Select(l => StrictJson.ParseObject(Encoding.UTF8.GetBytes(l))).ToList();
        var previous = Hashing.Genesis;
        var sequence = 0L;
        using var stream = new FileStream(w.LedgerPath, FileMode.Create, FileAccess.Write);
        for (var d = 0; d < decisions; d++)
        {
            var id = "decision-" + d;
            foreach (var t in template)
            {
                var m = new Dictionary<string, object?>(t);
                var p = new Dictionary<string, object?>((Dictionary<string, object?>)t["payload"]!) { ["governanceDecisionId"] = id };
                (m["payload"], m["decision_id"], m["entry_id"], m["sequence"], m["prev_hash"]) = (p, id, Guid.NewGuid().ToString(), sequence++, previous);
                m.Remove("entry_hash");
                previous = CanonicalJson.Hash(m);
                m["entry_hash"] = previous;
                stream.Write(CanonicalJson.StoredForm(m));
                stream.WriteByte((byte)'\n');
            }
        }

        w.Custody.SaveTip(new KnownTip(TrailWorld.LedgerId, -1, Hashing.Genesis, 0));
    }

    [Theory]
    [InlineData(1_000)]
    [InlineData(10_000)]
    public async Task T3_36_and_T4_20_A_large_ledger_is_read_completely_and_the_time_is_recorded(int decisions)
    {
        await using var w = new TrailWorld();
        await w.DecideManyAsync(1);
        Grow(w, decisions);

        var clock = Stopwatch.StartNew();
        var report = w.Verify(VerificationProfile.Local, save: false);
        var verify = clock.ElapsedMilliseconds;
        // The first check of a ledger has to read every record. For a large ledger that can take longer than one decision may wait, so the API warms the writer up at start-up
        // (and a decision that does not wait long enough is answered "Unconfirmed", which another test covers). The same is done here, and the two times are recorded apart.
        var writer = w.Writer();
        clock.Restart();
        writer.WarmUp();
        var first = await writer.WriteAsync(await GrowthAndRecoveryTests.RegisteredAsync(w)); // queued behind the warm-up, so this returns when both are done
        var warmUp = clock.ElapsedMilliseconds;
        clock.Restart();
        var (status, _) = await w.DecideAsync(writer, total: TimeSpan.FromSeconds(10));
        var write = clock.ElapsedMilliseconds;
        output.WriteLine($"{decisions} decisions, {new FileInfo(w.LedgerPath).Length / 1024 / 1024} MB: verify {verify} ms, warm-up and first write {warmUp} ms, one decision written {write} ms ({status.Persistence} {status.ReasonCode})");

        Assert.Equal(VerificationStatus.Valid, report.Overall);
        Assert.Equal(decisions * 7 - 1, report.TipSequence);
        Assert.Equal(LedgerPersistenceStatus.Persisted, first.Status);
        Assert.Equal(LedgerPersistenceStatus.Persisted, status.Persistence);
        Assert.Equal(1, writer.FullChecks); // the warm-up read every record once; the writes after it did not have to again
        Assert.Equal((decisions + 2) * 7, w.Scan().Records.Count);
        var line = decisions * 7 / 2;
        w.WriteLines(w.Lines().Select((l, i) => i == line ? l.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2") : l));
        var damaged = w.Verify(VerificationProfile.Local, save: false);
        Assert.Equal(VerificationStatus.Invalid, damaged.Overall);
        Assert.Equal(line + 1, damaged.Findings.First(f => f.Severity == FindingSeverity.Error).Line);
    }
}
