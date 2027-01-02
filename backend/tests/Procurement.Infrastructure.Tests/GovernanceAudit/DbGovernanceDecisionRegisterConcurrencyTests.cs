using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Procurement.Core.Audit;
using Procurement.Infrastructure.GovernanceAudit;
using Xunit.Abstractions;

namespace Procurement.Infrastructure.Tests.GovernanceAudit;

/// <summary>
/// Phase 2 fix cycle. Two Windows runs showed 6 of 20 concurrent saves returning Unavailable. Cause (shown by the diagnostic runs described in the Phase 2 report):
/// SQLite allows one writer per file. All saves opened their own connection and queued inside SQLite's fixed 1 second busy handler. On Windows a commit holds the lock
/// for tens of milliseconds, so the whole queue took longer than 1 second and the last saves timed out (SQLITE_BUSY, code 5).
/// "Slow commit" in these tests makes every commit hold the write lock for 70 ms, which is the Windows condition, so the failure is reproducible on any machine.
/// </summary>
public class DbGovernanceDecisionRegisterConcurrencyTests
{
    private static readonly TimeSpan SlowCommit = TimeSpan.FromMilliseconds(70);
    private readonly ITestOutputHelper _output;

    // The slow commit is emulated with an asynchronous wait while the write lock is held, so no pool thread is blocked and the tests do not change any process-wide thread setting.

    public DbGovernanceDecisionRegisterConcurrencyTests(ITestOutputHelper output) => _output = output;

    // For the tests of the queue itself (its length, its time limit, the load it puts on others): every row gets its own commit, as a status update does.
    // Rows saved together are tested in DbGovernanceDecisionRegisterSharedCommitTests.
    private static GovernanceRegisterWriteOptions OneRowPerCommit => new() { MaxRowsPerCommit = 1 };

    private static AuditTestEnvironment Ready()
    {
        var env = new AuditTestEnvironment();
        env.MigrateAudit();
        return env;
    }

    // Each save uses its OWN register object, as separate requests could. The write turn is per database file, not per object.
    private static Task<RegisterResult[]> SaveManyAsync(AuditTestEnvironment env, IReadOnlyList<GovernanceDecisionRecord> records, TimeSpan? commitDelay = null, GovernanceRegisterWriteOptions? options = null) =>
        Task.WhenAll(records.Select(r => Task.Run(() => env.Register(commitDelay: commitDelay, writeOptions: options).RecordAsync(r, CancellationToken.None))));

    private static List<GovernanceDecisionRecord> Distinct(int n) => Enumerable.Range(0, n).Select(_ => AuditTestEnvironment.Record()).ToList();

    private static async Task<HashSet<string>> StoredIdsAsync(AuditTestEnvironment env)
    {
        await using var db = env.Factory().CreateDbContext();
        return (await db.GovernanceDecisionRecords.Select(r => r.GovernanceDecisionId).ToListAsync()).ToHashSet();
    }

    // ---------- distinct ids ----------

    [Theory]
    [InlineData(20, false)]
    [InlineData(50, false)]
    [InlineData(20, true)]
    [InlineData(50, true)]
    public async Task Distinct_concurrent_saves_are_all_stored_even_when_every_commit_is_slow(int count, bool slow)
    {
        using var env = Ready();
        var records = Distinct(count);
        var clock = Stopwatch.StartNew();

        var results = await SaveManyAsync(env, records, slow ? SlowCommit : null);

        _output.WriteLine($"count={count} slowCommit={slow} saved={results.Count(r => r.Outcome == RegisterOutcome.Saved)} elapsedMs={clock.ElapsedMilliseconds}");
        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.Equal(count, await env.CountRowsAsync());
        Assert.Equal(records.Select(r => r.GovernanceDecisionId).ToHashSet(), await StoredIdsAsync(env));
    }

    [Fact]
    public async Task Repeated_runs_of_twenty_and_fifty_saves_never_lose_a_record()
    {
        var attempts = 0;
        var saved = 0;
        var failed = 0;
        var elapsed = new List<long>();
        for (var round = 0; round < 10; round++)
        {
            foreach (var count in new[] { 20, 50 })
            {
                using var env = Ready();
                var clock = Stopwatch.StartNew();
                var results = await SaveManyAsync(env, Distinct(count), count == 20 && round % 2 == 0 ? SlowCommit : null);
                elapsed.Add(clock.ElapsedMilliseconds);
                attempts += count;
                saved += results.Count(r => r.Outcome == RegisterOutcome.Saved);
                failed += results.Count(r => !r.IsSuccess);
                Assert.Equal(count, await env.CountRowsAsync());
            }
        }

        _output.WriteLine($"attempts={attempts} saved={saved} failed={failed} minMs={elapsed.Min()} maxMs={elapsed.Max()} avgMs={elapsed.Average():F0}");
        Assert.Equal(attempts, saved);
        Assert.Equal(0, failed);
    }

    // ---------- same id ----------

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Concurrent_saves_of_the_same_decision_give_one_row_one_Saved_and_the_rest_Duplicate(bool slow)
    {
        using var env = Ready();
        var id = Guid.NewGuid().ToString("D");
        var records = Enumerable.Range(0, 30).Select(_ => AuditTestEnvironment.Record(id)).ToList();

        var results = await SaveManyAsync(env, records, slow ? SlowCommit : null);

        Assert.Equal(1, results.Count(r => r.Outcome == RegisterOutcome.Saved));
        Assert.Equal(29, results.Count(r => r.Outcome == RegisterOutcome.Duplicate));
        Assert.Equal(1, await env.CountRowsAsync());
    }

    [Fact]
    public async Task Concurrent_saves_of_the_same_id_with_different_content_give_one_row_and_Conflicts_for_the_others()
    {
        using var env = Ready();
        var id = Guid.NewGuid().ToString("D");
        var records = Enumerable.Range(0, 10).Select(i => AuditTestEnvironment.Record(id, preparedRecords: "[{\"v\":" + i + "}]")).ToList();

        var results = await SaveManyAsync(env, records);

        Assert.Equal(1, results.Count(r => r.Outcome == RegisterOutcome.Saved));
        Assert.Equal(9, results.Count(r => r.Outcome == RegisterOutcome.Conflict));
        Assert.Equal(1, await env.CountRowsAsync());
    }

    // ---------- concurrent status updates ----------

    [Fact]
    public async Task Twenty_concurrent_updates_of_one_decision_give_exactly_one_winner()
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        await env.Register().RecordAsync(record, CancellationToken.None);
        var slowBefore = AuditTestEnvironment.SlowUpdatesDone;

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => Task.Run(() =>
            env.Register(commitDelay: SlowCommit).UpdateStatusAsync(record.GovernanceDecisionId, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))));

        Assert.Equal(1, results.Count(r => r.Outcome == RegisterOutcome.Saved));
        Assert.Equal(19, results.Count(r => r.Outcome == RegisterOutcome.StatusRefused));
        var read = await env.Register().FindAsync(record.GovernanceDecisionId, CancellationToken.None);
        Assert.Equal(LedgerPersistenceStatus.AttemptPending, read!.LatestPersistenceStatus);
        Assert.Equal(1, read.AttemptCount);
        Assert.True(AuditTestEnvironment.SlowUpdatesDone - slowBefore >= 20, "The updates did not go through the slow commit, so this test would prove nothing about slow updates.");
    }

    [Fact]
    public async Task Updates_of_twenty_different_decisions_at_once_all_succeed()
    {
        using var env = Ready();
        var records = Distinct(20);
        await SaveManyAsync(env, records);
        var slowBefore = AuditTestEnvironment.SlowUpdatesDone;

        var results = await Task.WhenAll(records.Select(r => Task.Run(() =>
            env.Register(commitDelay: SlowCommit).UpdateStatusAsync(r.GovernanceDecisionId, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))));

        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        await using var db = env.Factory().CreateDbContext();
        Assert.Equal(20, await db.GovernanceDecisionRecords.CountAsync(r => r.LatestPersistenceStatus == LedgerPersistenceStatus.AttemptPending));
        Assert.True(AuditTestEnvironment.SlowUpdatesDone - slowBefore >= 20);
    }

    [Fact]
    public async Task Saves_and_updates_at_the_same_time_all_finish_correctly()
    {
        using var env = Ready();
        var first = Distinct(10);
        await SaveManyAsync(env, first);
        var newRecords = Distinct(10);

        var saves = SaveManyAsync(env, newRecords, SlowCommit);
        var updates = Task.WhenAll(first.Select(r => Task.Run(() =>
            env.Register(commitDelay: SlowCommit).UpdateStatusAsync(r.GovernanceDecisionId, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None))));
        await Task.WhenAll(saves, updates);

        Assert.All(await saves, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.All(await updates, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.Equal(20, await env.CountRowsAsync());
    }

    // ---------- other readers and other databases ----------

    [Fact]
    public async Task Saves_still_all_succeed_while_another_connection_keeps_reading_the_audit_database()
    {
        using var env = Ready();
        using var stop = new CancellationTokenSource();
        var reads = 0;
        var reader = Task.Run(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                using var connection = new SqliteConnection(env.AuditConnection);
                connection.Open();
                using var command = connection.CreateCommand();
                command.CommandText = "SELECT COUNT(*) FROM GovernanceDecisionRecords";
                _ = command.ExecuteScalar();
                Interlocked.Increment(ref reads);
            }
        });

        var results = await SaveManyAsync(env, Distinct(20), SlowCommit);
        await stop.CancelAsync();
        await reader;

        _output.WriteLine($"reads during the saves: {reads}");
        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.Equal(20, await env.CountRowsAsync());
        Assert.True(reads > 0);
    }

    [Fact]
    public async Task Saves_all_succeed_while_procurement_database_writes_continue_and_those_writes_also_succeed()
    {
        using var env = Ready();
        env.MigrateProcurement();
        using var stop = new CancellationTokenSource();
        var procurementWrites = 0;
        var procurementFailures = 0;
        var other = Task.Factory.StartNew(() =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    using var connection = new SqliteConnection(env.ProcurementConnection);
                    connection.Open();
                    using var command = connection.CreateCommand();
                    command.CommandText = "CREATE TABLE IF NOT EXISTS ZzScratch (Id INTEGER PRIMARY KEY, V TEXT); INSERT INTO ZzScratch (V) VALUES ('x');";
                    command.ExecuteNonQuery();
                    Interlocked.Increment(ref procurementWrites);
                }
                catch (SqliteException)
                {
                    Interlocked.Increment(ref procurementFailures);
                }
            }
        }, TaskCreationOptions.LongRunning); // its own thread, so a busy thread pool on a small machine cannot delay it

        // Do not start the saves until the procurement writer is really running.
        var waited = Stopwatch.StartNew();
        while (Volatile.Read(ref procurementWrites) == 0 && waited.Elapsed < TimeSpan.FromSeconds(10))
        {
            await Task.Delay(5);
        }

        var results = await SaveManyAsync(env, Distinct(50), SlowCommit, OneRowPerCommit);
        await stop.CancelAsync();
        await other;

        _output.WriteLine($"procurement writes={procurementWrites} failures={procurementFailures}");
        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.Equal(0, procurementFailures); // the audit queue does not block procurement
        Assert.True(procurementWrites > 10);
    }

    [Fact]
    public async Task A_slow_write_on_one_audit_file_does_not_delay_writes_to_a_different_audit_file()
    {
        using var slowEnv = Ready();
        using var fastEnv = Ready();
        var slowSaves = SaveManyAsync(slowEnv, Distinct(10), TimeSpan.FromMilliseconds(400), OneRowPerCommit); // about 4 seconds of queue on file A (inside the 5 second limit)

        var fast = await SaveManyAsync(fastEnv, Distinct(5));

        Assert.All(fast, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.False(slowSaves.IsCompleted, "File B only finished after file A's whole queue, so it waited behind file A."); // an order check, not a stopwatch
        Assert.All(await slowSaves, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
    }

    // ---------- limits, cancellation, timeout ----------

    [Fact]
    public async Task A_burst_of_one_hundred_slow_saves_loses_no_row_with_the_default_limit()
    {
        using var env = Ready();
        var records = Distinct(100); // 100 commits of 70 ms: 7 seconds, more than the earlier 5 second limit

        var results = await SaveManyAsync(env, records, SlowCommit, OneRowPerCommit);

        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.Equal(records.Select(r => r.GovernanceDecisionId).ToHashSet(), await StoredIdsAsync(env));
    }

    [Fact]
    public async Task When_the_write_time_limit_is_too_short_the_late_saves_say_so_and_every_Saved_result_really_is_stored()
    {
        using var env = Ready();
        var records = Distinct(10);
        var options = new GovernanceRegisterWriteOptions { WriteTimeLimit = TimeSpan.FromMilliseconds(300), MaxRowsPerCommit = 1 };

        var sw = Stopwatch.StartNew();
        var timed = await Task.WhenAll(records.Select(r => Task.Run(async () =>
        {
            var began = sw.ElapsedMilliseconds;
            var res = await env.Register(commitDelay: TimeSpan.FromMilliseconds(100), writeOptions: options).RecordAsync(r, CancellationToken.None);
            return (res, ms: sw.ElapsedMilliseconds, began);
        })));
        _output.WriteLine("finish times ms: " + string.Join(",", timed.Select(t => t.ms).OrderBy(x => x)) + " began: " + string.Join(",", timed.Select(t => t.began).OrderBy(x => x)));
        var results = timed.Select(t => t.res).ToArray();

        var stored = await StoredIdsAsync(env);
        var savedIds = records.Zip(results).Where(p => p.Second.IsSuccess).Select(p => p.First.GovernanceDecisionId).ToHashSet();
        var timedOut = results.Where(r => !r.IsSuccess).ToList();
        _output.WriteLine($"saved={savedIds.Count} timedOut={timedOut.Count} stored={stored.Count}");
        Assert.NotEmpty(timedOut);
        Assert.All(timedOut, r => Assert.Equal(RegisterOutcome.Unavailable, r.Outcome));
        Assert.All(timedOut, r => Assert.Equal(AuditReasonCodes.RegisterWriteTimeout, r.ReasonCode));
        Assert.Subset(stored, savedIds); // a Saved answer is never a false answer
        Assert.True(stored.Count - savedIds.Count <= 1, "At most one write may finish in the same instant its limit ended."); // never a silent bulk loss or gain
    }

    [Fact]
    public async Task A_timed_out_queue_gives_the_turn_back_so_the_next_save_works()
    {
        using var env = Ready();
        var options = new GovernanceRegisterWriteOptions { WriteTimeLimit = TimeSpan.FromMilliseconds(200), MaxRowsPerCommit = 1 };
        _ = await SaveManyAsync(env, Distinct(8), TimeSpan.FromMilliseconds(100), options);

        var after = await env.Register().RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);

        Assert.Equal(RegisterOutcome.Saved, after.Outcome);
    }

    [Fact]
    public async Task A_cancelled_caller_gets_Unavailable_and_nothing_is_stored_and_the_turn_is_released()
    {
        using var env = Ready();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var result = await env.Register().RecordAsync(AuditTestEnvironment.Record(), cts.Token);

        Assert.Equal(RegisterOutcome.Unavailable, result.Outcome);
        Assert.Equal(0, await env.CountRowsAsync());
        Assert.Equal(RegisterOutcome.Saved, (await env.Register().RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None)).Outcome);
    }

    [Fact]
    public async Task A_short_lock_held_by_someone_else_is_waited_out()
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        var holder = env.HoldWriteLock(env.AuditConnection);
        var release = Task.Run(async () => { await Task.Delay(300); holder.Dispose(); });

        var result = await env.Register().RecordAsync(record, CancellationToken.None);
        await release;

        Assert.Equal(RegisterOutcome.Saved, result.Outcome);
        Assert.Equal(1, await env.CountRowsAsync());
    }

    [Fact]
    public async Task A_lock_that_fails_the_first_try_at_once_gets_one_bounded_retry_and_then_succeeds_when_the_lock_ends()
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        var noWait = env.AuditConnection + ";Default Timeout=0"; // SQLite reports BUSY at once instead of waiting
        var holder = env.HoldWriteLock(env.AuditConnection);
        var options = new GovernanceRegisterWriteOptions { MaxLockAttempts = 2, LockRetryPause = TimeSpan.FromMilliseconds(400) };
        var release = Task.Run(async () => { await Task.Delay(150); holder.Dispose(); });

        var result = await env.Register(noWait, writeOptions: options).RecordAsync(record, CancellationToken.None);
        await release;

        Assert.Equal(RegisterOutcome.Saved, result.Outcome);
        Assert.Equal(1, await env.CountRowsAsync());
    }

    [Fact]
    public async Task A_try_that_already_waited_the_whole_SQLite_timeout_is_not_repeated()
    {
        using var env = Ready();
        var logger = new ListLogger();
        RegisterResult result;
        using (env.HoldWriteLock(env.AuditConnection))
        {
            result = await env.Register(logger: logger).RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        }

        Assert.Equal(RegisterOutcome.Unavailable, result.Outcome);
        Assert.DoesNotContain(logger.Lines, l => l.Contains("It will try again", StringComparison.Ordinal)); // the retry itself is what must not happen; a stopwatch only hints at it
        Assert.Contains(logger.Lines, l => l.Contains("SQLite code 5", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_lock_that_never_ends_gives_Unavailable_after_a_bounded_time_with_no_unbounded_retry()
    {
        using var env = Ready();
        var options = new GovernanceRegisterWriteOptions { MaxLockAttempts = 2, WriteTimeLimit = TimeSpan.FromSeconds(5) };
        var clock = Stopwatch.StartNew();
        RegisterResult result;
        using (env.HoldWriteLock(env.AuditConnection))
        {
            result = await env.Register(writeOptions: options).RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        }

        Assert.Equal(RegisterOutcome.Unavailable, result.Outcome);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Waited {clock.ElapsedMilliseconds} ms."); // only guards against an endless wait
        Assert.Equal(0, await env.CountRowsAsync());
    }

    // ---------- a write that outlives its caller (review finding W-13) ----------

    [Fact]
    public async Task A_write_that_outlives_its_waiting_caller_still_finishes_is_stored_and_gives_the_turn_back()
    {
        using var env = Ready();
        var abandoned = AuditTestEnvironment.Record();

        // The caller stops waiting (as the recorder does at its limit) while the write still holds the turn.
        var write = env.Register(commitDelay: TimeSpan.FromMilliseconds(600)).RecordAsync(abandoned, CancellationToken.None);
        Assert.NotSame(write, await Task.WhenAny(write, Task.Delay(100)));

        var next = await env.Register().RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);

        Assert.Equal(RegisterOutcome.Saved, next.Outcome); // the next decision waited its turn and was saved
        Assert.True(write.IsCompleted, "The next write must not overtake the one that holds the turn.");
        Assert.Equal(RegisterOutcome.Saved, (await write).Outcome); // the abandoned write is not lost: a late row is better than no row
        Assert.Equal(2, await env.CountRowsAsync());
    }

    [Fact]
    public async Task A_write_stuck_behind_another_process_holds_the_turn_only_until_the_SQLite_wait_ends()
    {
        using var env = Ready();
        var holder = env.HoldWriteLock(env.AuditConnection);
        var stuck = await env.Register().RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        holder.Dispose();

        var next = await env.Register().RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);

        Assert.Equal(RegisterOutcome.Unavailable, stuck.Outcome); // it ended by itself: the turn is never held for ever
        Assert.Equal(RegisterOutcome.Saved, next.Outcome);
        Assert.Equal(1, await env.CountRowsAsync());
    }

    // ---------- diagnostics stay private ----------

    private sealed class ListLogger : ILogger<DbGovernanceDecisionRegister>
    {
        public ConcurrentQueue<string> Lines { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Lines.Enqueue(formatter(state, exception));
            if (exception is not null)
            {
                Lines.Enqueue("EXCEPTION-OBJECT-LOGGED");
            }
        }
    }

    [Fact]
    public async Task The_log_records_the_SQLite_error_code_for_diagnosis_but_never_the_message_the_path_or_the_exception_object()
    {
        using var env = Ready();
        var logger = new ListLogger();
        var options = new GovernanceRegisterWriteOptions { MaxLockAttempts = 1 };
        using (env.HoldWriteLock(env.AuditConnection))
        {
            await env.Register(logger: logger, writeOptions: options).RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        }

        var text = string.Join("\n", logger.Lines);
        Assert.Contains("SQLite code 5", text);
        Assert.DoesNotContain("database is locked", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(env.Folder, text);
        Assert.DoesNotContain("EXCEPTION-OBJECT-LOGGED", text);
    }

    [Fact]
    public async Task The_failure_result_given_to_callers_never_contains_database_details()
    {
        using var env = Ready();
        var options = new GovernanceRegisterWriteOptions { MaxLockAttempts = 1 };
        RegisterResult result;
        using (env.HoldWriteLock(env.AuditConnection))
        {
            result = await env.Register(writeOptions: options).RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        }

        Assert.Equal(AuditReasonCodes.RegisterUnavailable, result.ReasonCode);
        Assert.Null(result.Record);
        Assert.DoesNotContain("locked", result.ReasonCode, StringComparison.OrdinalIgnoreCase);
    }

    // ---------- limitations L5 and L6 (closed in Phase 9) ----------

    [Fact]
    public async Task Too_many_waiting_saves_are_refused_at_once_and_the_rest_is_stored()
    {
        using var env = Ready();
        var options = new GovernanceRegisterWriteOptions { MaxWaitingWrites = 5 };
        var records = Distinct(30);

        var results = await SaveManyAsync(env, records, SlowCommit, options);

        var stored = await StoredIdsAsync(env);
        var refused = results.Where(r => !r.IsSuccess).ToList();
        Assert.True(refused.Count > 0);
        Assert.All(refused, r => Assert.Equal((RegisterOutcome.Unavailable, AuditReasonCodes.RegisterBusy), (r.Outcome, r.ReasonCode)));
        Assert.Equal(30, stored.Count + refused.Count);
        Assert.All(records.Zip(results), x => Assert.Equal(x.Second.IsSuccess, stored.Contains(x.First.GovernanceDecisionId))); // "refused" really means "not stored"

        // The places are given back: the next saves work, also after refusals.
        Assert.All(await SaveManyAsync(env, Distinct(5), null, options), r => Assert.True(r.IsSuccess));
    }

    [Fact]
    public async Task A_stop_can_wait_until_the_waiting_saves_are_done()
    {
        using var env = Ready();
        string connection;
        await using (var db = env.Factory().CreateDbContext())
        {
            connection = db.Database.GetConnectionString()!;
        }

        var saves = SaveManyAsync(env, Distinct(10), SlowCommit);
        while (await GovernanceAuditWriteCoordinator.WaitUntilIdleAsync(connection, TimeSpan.Zero) < 5)
        {
            await Task.Delay(5);
        }

        Assert.True(await GovernanceAuditWriteCoordinator.WaitUntilIdleAsync(connection, TimeSpan.FromMilliseconds(50)) > 0); // it does not wait longer than allowed
        Assert.Equal(0, await GovernanceAuditWriteCoordinator.WaitUntilIdleAsync(connection, TimeSpan.FromSeconds(30)));
        Assert.Equal(10, (await StoredIdsAsync(env)).Count);
        Assert.All(await saves, r => Assert.True(r.IsSuccess));
    }
}
