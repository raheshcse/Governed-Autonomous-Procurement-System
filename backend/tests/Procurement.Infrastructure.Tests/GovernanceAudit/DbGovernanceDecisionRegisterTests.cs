using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Audit;
using Procurement.Infrastructure.GovernanceAudit;

namespace Procurement.Infrastructure.Tests.GovernanceAudit;

/// <summary>Phase 2 register tests on a real SQLite file: save, duplicate, conflict, restart, concurrency, failure, status moves. Test IDs refer to Phase-1B-Test-Catalogue.md.</summary>
public class DbGovernanceDecisionRegisterTests
{
    private static AuditTestEnvironment Ready()
    {
        var env = new AuditTestEnvironment();
        env.MigrateAudit();
        return env;
    }

    // ---------- save and read ----------

    [Fact]
    public async Task A_decision_is_saved_and_read_back_with_every_column_equal()
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();

        var saved = await env.Register().RecordAsync(record, CancellationToken.None);
        var read = await env.Register().FindAsync(record.GovernanceDecisionId, CancellationToken.None);

        Assert.Equal(RegisterOutcome.Saved, saved.Outcome);
        Assert.NotNull(read);
        Assert.True(read!.Id > 0);
        Assert.True(record.HasSameContentAs(read));
        Assert.Equal(record.RecordedAt, read.RecordedAt);
        Assert.Equal(record.EvaluatedAt, read.EvaluatedAt);
        Assert.Equal(LedgerPersistenceStatus.NotAttempted, read.LatestPersistenceStatus);
        Assert.Null(read.InitialPersistenceStatus);
        Assert.Equal(0, read.AttemptCount);
        Assert.Equal(ReconciliationStatus.NotReconciled, read.ReconciliationStatus);
        Assert.Null(read.ConfirmedCheckpointReference);
        Assert.Equal(record.PreparedRecords, read.PreparedRecords);
    }

    [Fact]
    public async Task A_missing_decision_is_not_found()
    {
        using var env = Ready();

        Assert.Null(await env.Register().FindAsync("no-such-id", CancellationToken.None));
    }

    // ---------- duplicates and conflicts (T2-13, T2-14, T2-18, T2-25) ----------

    [Fact]
    public async Task The_same_id_with_the_same_content_is_stored_once_and_the_existing_row_is_returned()
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        var register = env.Register();

        var first = await register.RecordAsync(record, CancellationToken.None);
        var second = await register.RecordAsync(AuditTestEnvironment.Record(record.GovernanceDecisionId), CancellationToken.None);

        Assert.Equal(RegisterOutcome.Saved, first.Outcome);
        Assert.Equal(RegisterOutcome.Duplicate, second.Outcome);
        Assert.True(second.IsSuccess);
        Assert.Equal(1, await env.CountRowsAsync());
    }

    [Fact]
    public async Task The_same_id_with_different_content_is_refused_and_the_first_row_is_unchanged()
    {
        using var env = Ready();
        var first = AuditTestEnvironment.Record(outcome: "Allowed");
        var register = env.Register();
        await register.RecordAsync(first, CancellationToken.None);

        var second = await register.RecordAsync(AuditTestEnvironment.Record(first.GovernanceDecisionId, outcome: "Denied"), CancellationToken.None);

        Assert.Equal(RegisterOutcome.Conflict, second.Outcome);
        Assert.Equal(AuditReasonCodes.DecisionConflict, second.ReasonCode);
        Assert.False(second.IsSuccess);
        var stored = await register.FindAsync(first.GovernanceDecisionId, CancellationToken.None);
        Assert.Equal("Allowed", stored!.GovernanceOutcome);
        Assert.Equal(1, await env.CountRowsAsync());
    }

    [Fact]
    public async Task Concurrent_saves_of_one_id_leave_one_row_and_never_throw()
    {
        using var env = Ready();
        var id = Guid.NewGuid().ToString("D");

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ =>
            Task.Run(() => env.Register().RecordAsync(AuditTestEnvironment.Record(id), CancellationToken.None))));

        Assert.Equal(1, await env.CountRowsAsync());
        Assert.All(results, r => Assert.True(r.IsSuccess, $"{r.Outcome} {r.ReasonCode}"));
        Assert.Equal(1, results.Count(r => r.Outcome == RegisterOutcome.Saved));
    }

    [Fact]
    public async Task Concurrent_saves_of_different_ids_are_all_stored()
    {
        using var env = Ready();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ =>
            Task.Run(() => env.Register().RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None))));

        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.Equal(20, await env.CountRowsAsync());
    }

    /// <summary>
    /// The original test above passes on a fast disk even without the fix (it is a smoke test). This variant adds a 70 ms commit, as seen on the Windows runs,
    /// so the old behaviour (SQLITE_BUSY for the last saves) fails here. Fix cycle 1.
    /// </summary>
    [Theory]
    [InlineData(20)]
    [InlineData(50)]
    public async Task Concurrent_saves_of_different_ids_are_all_stored_even_when_each_commit_is_slow(int count)
    {
        using var env = Ready();
        var delay = TimeSpan.FromMilliseconds(70);

        var results = await Task.WhenAll(Enumerable.Range(0, count).Select(_ =>
            Task.Run(() => env.Register(commitDelay: delay).RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None))));

        Assert.All(results, r => Assert.True(r.Outcome == RegisterOutcome.Saved, $"{r.Outcome} {r.ReasonCode}"));
        Assert.Equal(count, await env.CountRowsAsync());
    }

    // ---------- restart (T2-26) ----------

    [Fact]
    public async Task A_saved_decision_survives_a_restart_with_the_template_byte_for_byte()
    {
        using var env = Ready();
        var template = "[{\"governanceDecisionId\":\"x\",\"text\":\"caf\\u00e9\"}]";
        var record = AuditTestEnvironment.Record(preparedRecords: template);
        await env.Register().RecordAsync(record, CancellationToken.None);

        // "Restart": everything is rebuilt from the file, and the migration runs again.
        SqliteConnectionCleanup();
        env.MigrateAudit();
        var read = await env.Register().FindAsync(record.GovernanceDecisionId, CancellationToken.None);

        Assert.Equal(template, read!.PreparedRecords);
        Assert.Equal(record.PreparedRecordsHash, read.PreparedRecordsHash);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(read.PreparedRecords!))).ToLowerInvariant(), read.PreparedRecordsHash);
        Assert.Equal(1, await env.CountRowsAsync());
    }

    [Fact]
    public async Task A_status_change_survives_a_restart()
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        await env.Register().RecordAsync(record, CancellationToken.None);
        await env.Register().UpdateStatusAsync(record.GovernanceDecisionId, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None);

        SqliteConnectionCleanup();
        var read = await env.Register().FindAsync(record.GovernanceDecisionId, CancellationToken.None);

        Assert.Equal(LedgerPersistenceStatus.AttemptPending, read!.LatestPersistenceStatus);
        Assert.Equal(1, read.AttemptCount);
    }

    private static void SqliteConnectionCleanup() => Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();

    // ---------- failures (F1, F16, T2-10, T2-12, T2-15) ----------

    [Fact]
    public async Task A_missing_folder_gives_unavailable_and_never_throws()
    {
        using var env = new AuditTestEnvironment();
        var missing = $"Data Source={Path.Combine(env.Folder, "no-such-folder", "audit.db")};Pooling=False";

        var result = await env.Register(missing).RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);

        Assert.Equal(RegisterOutcome.Unavailable, result.Outcome);
        Assert.Equal(AuditReasonCodes.RegisterUnavailable, result.ReasonCode);
        Assert.False(result.IsSuccess);
    }

    [Fact]
    public async Task A_database_that_was_never_migrated_gives_unavailable()
    {
        using var env = new AuditTestEnvironment(); // no migration

        var result = await env.Register().RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);

        Assert.Equal(RegisterOutcome.Unavailable, result.Outcome);
    }

    [Fact]
    public async Task A_dropped_table_gives_unavailable_for_save_update_and_it_does_not_throw()
    {
        using var env = Ready();
        await using (var db = env.Factory().CreateDbContext())
        {
            await db.Database.ExecuteSqlRawAsync("DROP TABLE GovernanceDecisionRecords");
        }

        var register = env.Register();
        var save = await register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        var update = await register.UpdateStatusAsync("x", LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None);

        Assert.Equal(RegisterOutcome.Unavailable, save.Outcome);
        Assert.Equal(RegisterOutcome.Unavailable, update.Outcome);
    }

    [Fact]
    public async Task A_locked_database_gives_a_quick_unavailable_not_a_long_wait_and_leaves_no_late_row()
    {
        using var env = Ready();
        var register = env.Register();
        var record = AuditTestEnvironment.Record();

        RegisterResult result;
        var clock = Stopwatch.StartNew();
        using (env.HoldWriteLock(env.AuditConnection))
        {
            result = await register.RecordAsync(record, CancellationToken.None);
        }

        Assert.Equal(RegisterOutcome.Unavailable, result.Outcome);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"The save waited {clock.ElapsedMilliseconds} ms.");
        Assert.Equal(0, await env.CountRowsAsync()); // nothing appears after the lock is released
        await Task.Delay(300);
        Assert.Equal(0, await env.CountRowsAsync());
    }

    [Fact]
    public async Task A_failed_save_leaves_nothing_behind_and_the_next_save_works()
    {
        using var env = Ready();
        var register = env.Register();
        RegisterResult failed;
        using (env.HoldWriteLock(env.AuditConnection))
        {
            failed = await register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        }

        var next = AuditTestEnvironment.Record();
        var second = await register.RecordAsync(next, CancellationToken.None);

        Assert.Equal(RegisterOutcome.Unavailable, failed.Outcome);
        Assert.Equal(RegisterOutcome.Saved, second.Outcome);
        Assert.Equal(1, await env.CountRowsAsync());
    }

    [Fact]
    public async Task Retrying_after_a_lost_answer_creates_no_duplicate()
    {
        // The first call committed but its answer was lost: simulated by calling twice with identical content.
        using var env = Ready();
        var record = AuditTestEnvironment.Record();

        await env.Register().RecordAsync(record, CancellationToken.None);
        var retry = await env.Register().RecordAsync(AuditTestEnvironment.Record(record.GovernanceDecisionId), CancellationToken.None);

        Assert.Equal(RegisterOutcome.Duplicate, retry.Outcome);
        Assert.Equal(1, await env.CountRowsAsync());
    }

    // ---------- status moves (T2-20) ----------

    public static IEnumerable<object[]> AllPairs() =>
        from from_ in Enum.GetValues<LedgerPersistenceStatus>()
        from to in Enum.GetValues<LedgerPersistenceStatus>()
        select new object[] { from_, to };

    [Theory]
    [MemberData(nameof(AllPairs))]
    public async Task Only_the_listed_status_moves_are_accepted_and_every_other_move_leaves_the_row_unchanged(LedgerPersistenceStatus from, LedgerPersistenceStatus to)
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        await env.Register().RecordAsync(record, CancellationToken.None);
        await env.SetStoredStatusAsync(record.GovernanceDecisionId, from);

        var result = await env.Register().UpdateStatusAsync(record.GovernanceDecisionId, from, to, "CODE", CancellationToken.None);
        var stored = await env.Register().FindAsync(record.GovernanceDecisionId, CancellationToken.None);

        if (LedgerStatusTransitions.IsAllowed(from, to))
        {
            Assert.Equal(RegisterOutcome.Saved, result.Outcome);
            Assert.Equal(to, stored!.LatestPersistenceStatus);
            Assert.Equal("CODE", stored.LastReasonCode);
        }
        else
        {
            Assert.Equal(RegisterOutcome.StatusRefused, result.Outcome);
            Assert.Equal(from, stored!.LatestPersistenceStatus);
            Assert.Null(stored.LastReasonCode);
        }
    }

    [Fact]
    public void Persisted_never_moves_to_any_other_status()
    {
        Assert.All(Enum.GetValues<LedgerPersistenceStatus>(), to => Assert.False(LedgerStatusTransitions.IsAllowed(LedgerPersistenceStatus.Persisted, to)));
    }

    [Fact]
    public async Task An_update_that_names_the_wrong_expected_status_is_refused()
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        await env.Register().RecordAsync(record, CancellationToken.None);

        // The stored status is NotAttempted, but the caller believes it is Unconfirmed.
        var result = await env.Register().UpdateStatusAsync(record.GovernanceDecisionId, LedgerPersistenceStatus.Unconfirmed, LedgerPersistenceStatus.Persisted, null, CancellationToken.None);

        Assert.Equal(RegisterOutcome.StatusRefused, result.Outcome);
        Assert.Equal(LedgerPersistenceStatus.NotAttempted, (await env.Register().FindAsync(record.GovernanceDecisionId, CancellationToken.None))!.LatestPersistenceStatus);
    }

    [Fact]
    public async Task Two_updates_that_expect_the_same_status_cannot_both_win()
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        await env.Register().RecordAsync(record, CancellationToken.None);
        await env.Register().UpdateStatusAsync(record.GovernanceDecisionId, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None);

        var results = await Task.WhenAll(
            Task.Run(() => env.Register().UpdateStatusAsync(record.GovernanceDecisionId, LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.Persisted, null, CancellationToken.None)),
            Task.Run(() => env.Register().UpdateStatusAsync(record.GovernanceDecisionId, LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.NotPersisted, "X", CancellationToken.None)));

        Assert.Equal(1, results.Count(r => r.Outcome == RegisterOutcome.Saved));
        Assert.Equal(1, results.Count(r => r.Outcome == RegisterOutcome.StatusRefused));
    }

    [Fact]
    public async Task The_first_final_result_is_stored_once_as_the_initial_status_and_attempts_are_counted()
    {
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        var id = record.GovernanceDecisionId;
        await env.Register().RecordAsync(record, CancellationToken.None);
        var register = env.Register();

        await register.UpdateStatusAsync(id, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None);
        Assert.Null((await register.FindAsync(id, CancellationToken.None))!.InitialPersistenceStatus);

        await register.UpdateStatusAsync(id, LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.Unconfirmed, "WRT_APPEND_UNCONFIRMED", CancellationToken.None);
        await register.UpdateStatusAsync(id, LedgerPersistenceStatus.Unconfirmed, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None);
        await register.UpdateStatusAsync(id, LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.Persisted, null, CancellationToken.None);

        var stored = (await register.FindAsync(id, CancellationToken.None))!;
        Assert.Equal(LedgerPersistenceStatus.Persisted, stored.LatestPersistenceStatus);
        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, stored.InitialPersistenceStatus); // never changed after it was first set
        Assert.Equal(2, stored.AttemptCount);
    }

    [Fact]
    public async Task Updating_an_unknown_decision_reports_not_found()
    {
        using var env = Ready();

        var result = await env.Register().UpdateStatusAsync("nope", LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None);

        Assert.Equal(RegisterOutcome.NotFound, result.Outcome);
    }

    [Fact]
    public async Task The_register_stores_no_value_other_than_what_it_was_given_so_a_marker_in_the_template_is_the_only_place_text_can_live()
    {
        // Documents the boundary: the register does not invent or copy text. Data minimisation is enforced where the template is built (Api tests).
        using var env = Ready();
        var record = AuditTestEnvironment.Record();
        await env.Register().RecordAsync(record, CancellationToken.None);

        await using var db = env.Factory().CreateDbContext();
        var columns = db.Model.FindEntityType(typeof(GovernanceDecisionRecord))!.GetProperties().Select(p => p.Name).ToArray();

        Assert.DoesNotContain(columns, c => c.Contains("Request", StringComparison.OrdinalIgnoreCase) || c.Contains("Name", StringComparison.OrdinalIgnoreCase) && c != "SpecificationName");
        Assert.DoesNotContain(columns, c => c.Contains("Message", StringComparison.OrdinalIgnoreCase) || c.Contains("Exception", StringComparison.OrdinalIgnoreCase) || c.Contains("Conversation", StringComparison.OrdinalIgnoreCase));
    }
}
