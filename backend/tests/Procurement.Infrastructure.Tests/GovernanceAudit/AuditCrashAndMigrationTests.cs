using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Audit;
using Procurement.Infrastructure.GovernanceAudit;

namespace Procurement.Infrastructure.Tests.GovernanceAudit;

/// <summary>
/// Phase 2, fix cycle 2. T2-27 (restart after a killed process) and T2-36 (the audit migration keeps existing data).
/// A real process kill cannot be made portable inside a unit test, so the crash is reproduced as a "crash image": the database files are copied while a write
/// transaction is still open and uncommitted. That is exactly what a killed process leaves on disk. The copy is then opened as a restart would.
/// </summary>
public class AuditCrashAndMigrationTests
{
    private static string Connection(string path) => $"Data Source={path};Pooling=False;Default Timeout=1";

    private static int Count(string path)
    {
        using var c = new SqliteConnection(Connection(path));
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM GovernanceDecisionRecords";
        return Convert.ToInt32(cmd.ExecuteScalar());
    }

    [Fact]
    public async Task After_a_crash_in_the_middle_of_a_write_the_committed_rows_survive_and_the_half_written_row_does_not_exist()
    {
        using var env = new AuditTestEnvironment();
        env.MigrateAudit();
        var committed = AuditTestEnvironment.Record();
        await env.Register().RecordAsync(committed, CancellationToken.None);

        var imageFolder = Path.Combine(env.Folder, "crash-image");
        Directory.CreateDirectory(imageFolder);
        var imagePath = Path.Combine(imageFolder, "audit.db");

        // A second writer starts a transaction, writes a row, and "dies" before committing.
        using (var dying = new SqliteConnection(Connection(env.AuditPath)))
        {
            dying.Open();
            using var small = dying.CreateCommand();
            small.CommandText = "PRAGMA cache_size=1"; // forces uncommitted pages out of memory and into the write-ahead log, as a busy process would
            small.ExecuteNonQuery();
            using var begin = dying.CreateCommand();
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
            using var insert = dying.CreateCommand();
            insert.CommandText = "INSERT INTO GovernanceDecisionRecords (GovernanceDecisionId, RunId, RecordKind, RecordedAt, LatestPersistenceStatus, LastUpdatedAt, AttemptCount, ReconciliationStatus) VALUES ('half-written', 'run-x', 'Evaluated', '2026-12-23 00:00:00', 'NotAttempted', '2026-12-23 00:00:00', 0, 'NotReconciled')";
            insert.ExecuteNonQuery();
            using var bulk = dying.CreateCommand();
            bulk.CommandText = "UPDATE GovernanceDecisionRecords SET PreparedRecords = $big WHERE GovernanceDecisionId = 'half-written'";
            bulk.Parameters.AddWithValue("$big", new string('x', 400_000));
            bulk.ExecuteNonQuery();
            insert.CommandText = "SELECT 1";
            insert.ExecuteNonQuery();

            // The proof is only worth something if the half-written row really is on disk in the files being copied.
            using var mode = dying.CreateCommand();
            mode.CommandText = "PRAGMA journal_mode";
            Assert.Equal("wal", Convert.ToString(mode.ExecuteScalar()));
            var walPath = env.AuditPath + "-wal";
            Assert.True(File.Exists(walPath) && new FileInfo(walPath).Length > 0, "The dying transaction left nothing in the write-ahead log.");

            // Copy while the files are open (shared read), as a crash image taken from a disk would be.
            CopyShared(env.AuditPath, imagePath);
            CopyShared(walPath, imagePath + "-wal");

            // The connection is dropped here without COMMIT, as a killed process would.
        }

        // Restart over the crash image: migrate again, read, write.
        var restart = Connection(imagePath);
        var factory = env.Factory(restart);
        using (var db = factory.CreateDbContext())
        {
            db.Database.Migrate();
        }

        var register = env.Register(restart);
        Assert.Equal(1, Count(imagePath));
        var read = await register.FindAsync(committed.GovernanceDecisionId, CancellationToken.None);
        Assert.NotNull(read);
        Assert.Equal(committed.PreparedRecordsHash, read!.PreparedRecordsHash);
        Assert.Null(await register.FindAsync("half-written", CancellationToken.None));

        var next = await register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        Assert.Equal(RegisterOutcome.Saved, next.Outcome);
        Assert.Equal(2, Count(imagePath));
    }

    [Fact]
    public async Task Running_the_audit_migration_again_on_a_database_that_already_has_data_keeps_every_row_byte_for_byte()
    {
        using var env = new AuditTestEnvironment();
        env.MigrateAudit();
        for (var i = 0; i < 5; i++)
        {
            var r = AuditTestEnvironment.Record(preparedRecords: $"[{{\"n\":{i},\"text\":\"caf\\u00e9\"}}]");
            await env.Register().RecordAsync(r, CancellationToken.None);
        }

        var before = await DumpAsync(env.AuditPath);
        env.MigrateAudit();
        env.MigrateAudit();
        var after = await DumpAsync(env.AuditPath);

        Assert.Equal(5, after.Count);
        Assert.Equal(before, after);
        Assert.Empty(PendingMigrations(env));
    }

    [Fact]
    public async Task The_audit_migration_does_not_touch_the_procurement_database_and_the_procurement_migration_does_not_touch_the_audit_rows()
    {
        using var env = new AuditTestEnvironment();
        env.MigrateProcurement();
        var procurementTablesBefore = env.TableNames(env.ProcurementConnection);

        env.MigrateAudit();
        await env.Register().RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        var auditBefore = await DumpAsync(env.AuditPath);

        env.MigrateProcurement();

        Assert.Equal(procurementTablesBefore, env.TableNames(env.ProcurementConnection));
        Assert.DoesNotContain("GovernanceDecisionRecords", env.TableNames(env.ProcurementConnection));
        Assert.Equal(auditBefore, await DumpAsync(env.AuditPath));
    }

    private static void CopyShared(string from, string to)
    {
        using var source = new FileStream(from, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var target = new FileStream(to, FileMode.Create, FileAccess.Write);
        source.CopyTo(target);
    }

    private static IReadOnlyList<string> PendingMigrations(AuditTestEnvironment env)
    {
        using var db = env.Factory().CreateDbContext();
        return db.Database.GetPendingMigrations().ToList();
    }

    private static async Task<List<string>> DumpAsync(string path)
    {
        var rows = new List<string>();
        await using var c = new SqliteConnection(Connection(path));
        await c.OpenAsync();
        await using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM GovernanceDecisionRecords ORDER BY GovernanceDecisionId";
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync())
        {
            rows.Add(string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "<null>" : Convert.ToString(r.GetValue(i)))));
        }

        return rows;
    }
}
