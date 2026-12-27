using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Audit;
using Procurement.Infrastructure.GovernanceAudit;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Tests.GovernanceAudit;

/// <summary>
/// A throw-away folder holding a procurement database file and the audit database file that is placed beside it by the real location rule.
/// Nothing here touches backend/data. Both databases are created by the REAL migrations.
/// </summary>
internal sealed class AuditTestEnvironment : IDisposable
{
    private sealed class TestFactory : IDbContextFactory<GovernanceAuditDbContext>
    {
        private readonly DbContextOptions<GovernanceAuditDbContext> _options;

        public TestFactory(string connectionString, TimeSpan? commitDelay = null)
        {
            var builder = new DbContextOptionsBuilder<GovernanceAuditDbContext>().UseSqlite(connectionString);
            if (commitDelay is { } delay)
            {
                builder.AddInterceptors(new SlowCommit(delay), new SlowUpdate(delay));
            }

            _options = builder.Options;
        }

        public GovernanceAuditDbContext CreateDbContext() => new(_options);
    }

    /// <summary>
    /// Makes every save hold the database write lock for an extra time before it commits, the way a slow disk, a virus scanner or a slow fsync does (the Windows condition).
    /// EF does not open a transaction for a single INSERT, so this opens one itself, waits, then commits.
    /// </summary>
    private sealed class SlowCommit : Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesInterceptor
    {
        private readonly TimeSpan _delay;
        private readonly System.Runtime.CompilerServices.ConditionalWeakTable<DbContext, Microsoft.EntityFrameworkCore.Storage.IDbContextTransaction> _own = new();

        public SlowCommit(TimeSpan delay) => _delay = delay;

        public override Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> SavingChanges(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result)
        {
            Begin(eventData.Context!);
            return result;
        }

        public override ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> SavingChangesAsync(
            Microsoft.EntityFrameworkCore.Diagnostics.DbContextEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Begin(eventData.Context!);
            return ValueTask.FromResult(result);
        }

        public override int SavedChanges(Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesCompletedEventData eventData, int result)
        {
            Finish(eventData.Context!, commit: true);
            return result;
        }

        public override async ValueTask<int> SavedChangesAsync(Microsoft.EntityFrameworkCore.Diagnostics.SaveChangesCompletedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            // The write lock is held (the transaction is still open) while this waits, but no thread is blocked: the test behaves the same on a 2-core machine.
            await FinishAsync(eventData.Context!).ConfigureAwait(false);
            return result;
        }

        public override void SaveChangesFailed(Microsoft.EntityFrameworkCore.Diagnostics.DbContextErrorEventData eventData) => Finish(eventData.Context!, commit: false);

        public override Task SaveChangesFailedAsync(Microsoft.EntityFrameworkCore.Diagnostics.DbContextErrorEventData eventData, CancellationToken cancellationToken = default)
        {
            Finish(eventData.Context!, commit: false);
            return Task.CompletedTask;
        }

        private void Begin(DbContext context)
        {
            if (context.Database.CurrentTransaction is null)
            {
                _own.AddOrUpdate(context, context.Database.BeginTransaction());
            }
        }

        private async Task FinishAsync(DbContext context)
        {
            if (!_own.TryGetValue(context, out var transaction))
            {
                return;
            }

            _own.Remove(context);
            await Task.Delay(_delay).ConfigureAwait(false);
            await transaction.CommitAsync().ConfigureAwait(false);
            await transaction.DisposeAsync().ConfigureAwait(false);
        }

        private void Finish(DbContext context, bool commit)
        {
            if (!_own.TryGetValue(context, out var transaction))
            {
                return;
            }

            _own.Remove(context);
            if (commit)
            {
                Thread.Sleep(_delay);
                transaction.Commit();
            }
            else
            {
                transaction.Rollback();
            }

            transaction.Dispose();
        }
    }

    /// <summary>
    /// The same slow commit for status updates. <c>ExecuteUpdate</c> does not go through SaveChanges, so <see cref="SlowCommit"/> never sees it. This one opens a write
    /// transaction on the same connection before the UPDATE, holds it for the delay afterwards, then commits.
    /// </summary>
    private sealed class SlowUpdate : Microsoft.EntityFrameworkCore.Diagnostics.DbCommandInterceptor
    {
        private readonly TimeSpan _delay;

        public SlowUpdate(TimeSpan delay) => _delay = delay;

        private static bool Applies(System.Data.Common.DbCommand command) =>
            command.Transaction is null && command.CommandText.TrimStart().StartsWith("UPDATE", StringComparison.OrdinalIgnoreCase);

        private static async Task RunAsync(System.Data.Common.DbConnection connection, string sql)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        public override async ValueTask<Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int>> NonQueryExecutingAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandEventData eventData, Microsoft.EntityFrameworkCore.Diagnostics.InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Applies(command))
            {
                await RunAsync(command.Connection!, "BEGIN IMMEDIATE").ConfigureAwait(false);
            }

            return result;
        }

        public override async ValueTask<int> NonQueryExecutedAsync(
            System.Data.Common.DbCommand command, Microsoft.EntityFrameworkCore.Diagnostics.CommandExecutedEventData eventData, int result, CancellationToken cancellationToken = default)
        {
            if (Applies(command))
            {
                await Task.Delay(_delay, CancellationToken.None).ConfigureAwait(false);
                await RunAsync(command.Connection!, "COMMIT").ConfigureAwait(false);
                Interlocked.Increment(ref _slowUpdates);
            }

            return result;
        }
    }

    private static long _slowUpdates;

    /// <summary>How many status updates really were held open by the slow-update emulation (proof that a "slow update" test was slow).</summary>
    public static long SlowUpdatesDone => Interlocked.Read(ref _slowUpdates);

    public AuditTestEnvironment()
    {
        Folder = Path.Combine(Path.GetTempPath(), $"audit-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Folder);
        ProcurementPath = Path.Combine(Folder, "procurement.db");
        ProcurementConnection = $"Data Source={ProcurementPath};Pooling=False";
        AuditConnection = GovernanceAuditDatabaseLocation.Resolve(null, ProcurementConnection);
        AuditPath = GovernanceAuditDatabaseLocation.FilePath(AuditConnection);
    }

    public string Folder { get; }

    public string ProcurementPath { get; }

    public string ProcurementConnection { get; }

    public string AuditConnection { get; }

    public string AuditPath { get; }

    public IDbContextFactory<GovernanceAuditDbContext> Factory(string? connection = null, TimeSpan? commitDelay = null) => new TestFactory(connection ?? AuditConnection, commitDelay);

    public DbGovernanceDecisionRegister Register(
        string? connection = null,
        TimeProvider? time = null,
        TimeSpan? commitDelay = null,
        GovernanceRegisterWriteOptions? writeOptions = null,
        Microsoft.Extensions.Logging.ILogger<DbGovernanceDecisionRegister>? logger = null) =>
        new(Factory(connection, commitDelay), time, logger, writeOptions);

    public void MigrateAudit()
    {
        using var db = Factory().CreateDbContext();
        db.Database.Migrate();
    }

    public ProcurementDbContext ProcurementContext()
    {
        var options = new DbContextOptionsBuilder<ProcurementDbContext>().UseSqlite(ProcurementConnection).Options;
        return new ProcurementDbContext(options);
    }

    public void MigrateProcurement()
    {
        using var db = ProcurementContext();
        db.Database.Migrate();
    }

    public string[] TableNames(string connectionString)
    {
        using var connection = new SqliteConnection(connectionString);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' ORDER BY name";
        using var reader = command.ExecuteReader();
        var names = new List<string>();
        while (reader.Read())
        {
            names.Add(reader.GetString(0));
        }

        return names.ToArray();
    }

    /// <summary>Holds the database's write lock until disposed (a second connection that tries to write will have to wait).</summary>
    public IDisposable HoldWriteLock(string connectionString)
    {
        var connection = new SqliteConnection(connectionString);
        connection.Open();
        using (var command = connection.CreateCommand())
        {
            command.CommandText = "BEGIN IMMEDIATE";
            command.ExecuteNonQuery();
        }

        return new Lock(connection);
    }

    public static GovernanceDecisionRecord Record(string? id = null, string outcome = "Allowed", string preparedRecords = "[{\"a\":1}]") => new()
    {
        GovernanceDecisionId = id ?? Guid.NewGuid().ToString("D"),
        RunId = "run-1",
        RecordKind = GovernanceRecordKind.Evaluated,
        GovernanceOutcome = outcome,
        SealedProposalHash = new string('a', 64),
        EvaluatedAt = new DateTimeOffset(2026, 12, 23, 1, 0, 0, TimeSpan.Zero),
        RecordedAt = new DateTimeOffset(2026, 12, 23, 1, 0, 1, TimeSpan.Zero),
        SpecificationName = "procurement-governance",
        SpecificationVersion = "1.0.0",
        PolicyConfigurationHash = new string('b', 64),
        LatestPersistenceStatus = LedgerPersistenceStatus.NotAttempted,
        LastUpdatedAt = new DateTimeOffset(2026, 12, 23, 1, 0, 1, TimeSpan.Zero),
        PreparedRecords = preparedRecords,
        PreparedRecordsHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(preparedRecords))).ToLowerInvariant(),
    };

    public async Task<int> CountRowsAsync()
    {
        await using var db = Factory().CreateDbContext();
        return await db.GovernanceDecisionRecords.CountAsync();
    }

    /// <summary>Test-only: put a row into a given stored status, as if earlier steps had happened.</summary>
    public async Task SetStoredStatusAsync(string id, LedgerPersistenceStatus status)
    {
        await using var db = Factory().CreateDbContext();
        await db.GovernanceDecisionRecords.Where(r => r.GovernanceDecisionId == id).ExecuteUpdateAsync(s => s.SetProperty(r => r.LatestPersistenceStatus, status));
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp folder is harmless.
        }
    }

    private sealed class Lock : IDisposable
    {
        private readonly SqliteConnection _connection;

        public Lock(SqliteConnection connection) => _connection = connection;

        public void Dispose()
        {
            try
            {
                using var command = _connection.CreateCommand();
                command.CommandText = "ROLLBACK";
                command.ExecuteNonQuery();
            }
            finally
            {
                _connection.Dispose();
            }
        }
    }
}
