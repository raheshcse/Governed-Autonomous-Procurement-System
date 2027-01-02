using System.Diagnostics;
using System.Security.Cryptography;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Procurement.Infrastructure.GovernanceAudit;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Tests.GovernanceAudit;

/// <summary>
/// Phase 2, owner instruction 1: the audit database is genuinely isolated from the procurement database.
/// Each test proves one separate thing: a different file, different tables, different migration history, no shared lock, and no change to the procurement file.
/// </summary>
public class GovernanceAuditIsolationTests
{
    [Fact]
    public void The_audit_file_is_a_different_file_in_the_same_folder_as_the_procurement_file()
    {
        using var env = new AuditTestEnvironment();

        Assert.NotEqual(Path.GetFullPath(env.ProcurementPath), Path.GetFullPath(env.AuditPath), StringComparer.OrdinalIgnoreCase);
        Assert.Equal(Path.GetDirectoryName(env.ProcurementPath), Path.GetDirectoryName(env.AuditPath));
        Assert.EndsWith(".governance-audit.db", env.AuditPath);
    }

    [Fact]
    public void Each_database_holds_only_its_own_tables()
    {
        using var env = new AuditTestEnvironment();
        env.MigrateProcurement();
        env.MigrateAudit();

        var procurementTables = env.TableNames(env.ProcurementConnection);
        var auditTables = env.TableNames(env.AuditConnection);

        Assert.DoesNotContain("GovernanceDecisionRecords", procurementTables);
        // EF's own bookkeeping tables (history, lock) exist in both files. Everything else must be separate.
        Assert.Equal(new[] { "GovernanceDecisionRecords" }, auditTables.Where(n => !n.StartsWith("__EF", StringComparison.Ordinal)).ToArray());
        Assert.Contains("__EFMigrationsHistory", auditTables);
        Assert.Contains("Products", procurementTables);
        Assert.Empty(auditTables.Where(n => !n.StartsWith("__EF", StringComparison.Ordinal)).Intersect(procurementTables));
    }

    [Fact]
    public void The_two_databases_have_separate_migration_histories_and_the_procurement_history_is_unchanged()
    {
        using var env = new AuditTestEnvironment();
        env.MigrateProcurement();
        env.MigrateAudit();

        using var procurement = env.ProcurementContext();
        using var audit = env.Factory().CreateDbContext();
        var procurementApplied = procurement.Database.GetAppliedMigrations().ToArray();
        var auditApplied = audit.Database.GetAppliedMigrations().ToArray();

        Assert.Equal(5, procurementApplied.Length); // the procurement migrations (the fourth is the order workflow, the fifth the conversation history), none of the audit ones
        Assert.DoesNotContain(procurementApplied, m => m.Contains("Governance", StringComparison.OrdinalIgnoreCase));
        var only = Assert.Single(auditApplied);
        Assert.EndsWith("_AddGovernanceDecisionRegister", only);
        Assert.Equal(5, procurement.Database.GetMigrations().Count());
        Assert.Single(audit.Database.GetMigrations());
    }

    [Fact]
    public void Neither_model_has_changes_that_a_migration_does_not_cover()
    {
        using var env = new AuditTestEnvironment();
        env.MigrateProcurement();
        env.MigrateAudit();

        using var procurement = env.ProcurementContext();
        using var audit = env.Factory().CreateDbContext();
        Assert.False(procurement.Database.HasPendingModelChanges());
        Assert.False(audit.Database.HasPendingModelChanges());
    }

    [Fact]
    public void The_procurement_model_does_not_know_the_audit_table()
    {
        using var env = new AuditTestEnvironment();
        using var procurement = env.ProcurementContext();

        Assert.DoesNotContain(procurement.Model.GetEntityTypes(), t => t.GetTableName() == "GovernanceDecisionRecords");
        using var audit = env.Factory().CreateDbContext();
        Assert.Equal(new[] { "GovernanceDecisionRecords" }, audit.Model.GetEntityTypes().Select(t => t.GetTableName()).ToArray());
    }

    [Fact]
    public async Task A_write_lock_on_the_audit_file_does_not_block_procurement_reads_or_writes()
    {
        using var env = new AuditTestEnvironment();
        env.MigrateProcurement();
        env.MigrateAudit();

        using (env.HoldWriteLock(env.AuditConnection))
        {
            var clock = Stopwatch.StartNew();
            await using var db = env.ProcurementContext();
            await using var transaction = await db.Database.BeginTransactionAsync();
            var count = await db.Products.CountAsync();
            await db.Database.ExecuteSqlRawAsync("CREATE TABLE IF NOT EXISTS lock_probe (x INTEGER)");
            await db.Database.ExecuteSqlRawAsync("INSERT INTO lock_probe (x) VALUES (1)");
            await transaction.CommitAsync();

            Assert.True(count >= 0);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15), $"Procurement work waited {clock.ElapsedMilliseconds} ms for the audit lock.");
        }
    }

    [Fact]
    public async Task A_write_lock_on_the_procurement_file_does_not_block_the_register()
    {
        using var env = new AuditTestEnvironment();
        env.MigrateProcurement();
        env.MigrateAudit();
        var register = env.Register();

        using (env.HoldWriteLock(env.ProcurementConnection))
        {
            var clock = Stopwatch.StartNew();
            var result = await register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);

            Assert.True(result.IsSuccess);
            Assert.True(clock.Elapsed < TimeSpan.FromSeconds(15)); // the lock is held for the whole block, so success itself is the proof
        }
    }

    [Fact]
    public async Task Register_work_never_changes_a_single_byte_of_the_procurement_file()
    {
        using var env = new AuditTestEnvironment();
        env.MigrateProcurement();
        env.MigrateAudit();
        SqliteConnection.ClearAllPools();
        var before = SHA256.HashData(await File.ReadAllBytesAsync(env.ProcurementPath));
        var register = env.Register();

        for (var i = 0; i < 10; i++)
        {
            var record = AuditTestEnvironment.Record();
            await register.RecordAsync(record, CancellationToken.None);
            await register.UpdateStatusAsync(record.GovernanceDecisionId, Procurement.Core.Audit.LedgerPersistenceStatus.NotAttempted, Procurement.Core.Audit.LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None);
        }

        SqliteConnection.ClearAllPools();
        var after = SHA256.HashData(await File.ReadAllBytesAsync(env.ProcurementPath));
        Assert.Equal(before, after);
        Assert.Equal(10, await env.CountRowsAsync());
    }

    [Fact]
    public void The_location_rule_refuses_the_procurement_file()
    {
        using var env = new AuditTestEnvironment();

        Assert.Throws<InvalidOperationException>(() => GovernanceAuditDatabaseLocation.Resolve($"Data Source={env.ProcurementPath}", env.ProcurementConnection));
        Assert.Throws<InvalidOperationException>(() => GovernanceAuditDatabaseLocation.Resolve($"Data Source={Path.Combine(env.Folder, ".", "procurement.db")}", env.ProcurementConnection));
        if (OperatingSystem.IsWindows())
        {
            Assert.Throws<InvalidOperationException>(() => GovernanceAuditDatabaseLocation.Resolve($"Data Source={env.ProcurementPath.ToUpperInvariant()}", env.ProcurementConnection));
        }
    }

    [Theory]
    [InlineData("Data Source=:memory:")]
    [InlineData("Data Source=file:audit?mode=memory&cache=shared")]
    [InlineData("Data Source=")]
    public void The_location_rule_refuses_a_database_that_is_not_a_file(string audit)
    {
        using var env = new AuditTestEnvironment();

        Assert.Throws<InvalidOperationException>(() => GovernanceAuditDatabaseLocation.Resolve(audit, env.ProcurementConnection));
    }

    [Fact]
    public void An_explicit_audit_connection_string_is_used_and_gets_a_short_busy_timeout()
    {
        using var env = new AuditTestEnvironment();
        var explicitPath = Path.Combine(env.Folder, "elsewhere", "my-audit.db");

        var resolved = GovernanceAuditDatabaseLocation.Resolve($"Data Source={explicitPath}", env.ProcurementConnection);

        Assert.Equal(explicitPath, GovernanceAuditDatabaseLocation.FilePath(resolved));
        Assert.Equal(GovernanceAuditDatabaseLocation.BusyTimeoutSeconds, new SqliteConnectionStringBuilder(resolved).DefaultTimeout);
        Assert.Equal(1, GovernanceAuditDatabaseLocation.BusyTimeoutSeconds);
    }

    [Fact]
    public void A_procurement_database_in_another_folder_gets_its_audit_file_in_that_folder_never_in_backend_data()
    {
        var other = Path.Combine(Path.GetTempPath(), $"other-{Guid.NewGuid():N}", "x.db");

        var resolved = GovernanceAuditDatabaseLocation.Resolve(null, $"Data Source={other}");

        Assert.Equal(Path.Combine(Path.GetDirectoryName(other)!, "x.governance-audit.db"), GovernanceAuditDatabaseLocation.FilePath(resolved));
    }
}
