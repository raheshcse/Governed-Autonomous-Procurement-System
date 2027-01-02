using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Procurement.Core.Audit;

namespace Procurement.Infrastructure.GovernanceAudit;

/// <summary>
/// The decision register on its own SQLite file. Each call uses a NEW context from the factory, so a failed call leaves nothing behind for the next one.
/// It never throws for a storage failure (it returns <see cref="RegisterOutcome.Unavailable"/>) and logs only the decision id and the exception type, never exception text.
/// New rows that wait for the write turn at the same time are saved in one transaction; a caller is told "saved" only after the commit that holds its row.
/// A status update is one conditional UPDATE ("only if the stored status is the expected one"), so two updates cannot overwrite each other.
/// </summary>
public sealed class DbGovernanceDecisionRegister : IGovernanceDecisionRegister, IGovernanceRegisterMaintenance
{
    private readonly IDbContextFactory<GovernanceAuditDbContext> _factory;
    private readonly TimeProvider _time;
    private readonly ILogger _logger;
    private readonly GovernanceRegisterWriteOptions _write;

    public DbGovernanceDecisionRegister(
        IDbContextFactory<GovernanceAuditDbContext> factory,
        TimeProvider? time = null,
        ILogger<DbGovernanceDecisionRegister>? logger = null,
        GovernanceRegisterWriteOptions? writeOptions = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        _write = writeOptions ?? new GovernanceRegisterWriteOptions();
        _factory = factory;
        _time = time ?? TimeProvider.System;
        _logger = (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
    }

    public Task<RegisterResult> RecordAsync(GovernanceDecisionRecord record, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(record);
        return WriteAsync(record.GovernanceDecisionId, "save", cancellationToken, async (db, ct) =>
        {
            db.ChangeTracker.Clear();
            db.GovernanceDecisionRecords.Add(record);
            try
            {
                await db.SaveChangesAsync(ct).ConfigureAwait(false);
                return new RegisterResult(RegisterOutcome.Saved, record, null);
            }
            catch (DbUpdateException ex) when (!GovernanceAuditWriteCoordinator.IsTransientLock(ex))
            {
                // Perhaps the unique index fired (same id). Look in a clean context state; if the row is not there the failure was something else.
                db.ChangeTracker.Clear();
                var existing = await db.GovernanceDecisionRecords.AsNoTracking()
                    .FirstOrDefaultAsync(r => r.GovernanceDecisionId == record.GovernanceDecisionId, ct).ConfigureAwait(false);
                if (existing is null)
                {
                    throw;
                }

                if (existing.HasSameContentAs(record))
                {
                    return new RegisterResult(RegisterOutcome.Duplicate, existing, null);
                }

                _logger.LogError("Governance decision {DecisionId} already exists with different content. The new row was refused.", record.GovernanceDecisionId);
                return new RegisterResult(RegisterOutcome.Conflict, existing, AuditReasonCodes.DecisionConflict);
            }
        }, newRow: record);
    }

    /// <summary>
    /// Runs one write: waits for this process's single write turn on this database file (bounded), then tries the work. A short SQLite lock error is retried a few times
    /// inside the same overall time limit. Anything else, or running out of time, gives Unavailable and leaves nothing half written.
    /// A <paramref name="newRow"/> that cannot be written at once is saved together with the other rows that wait (see <see cref="SaveWaitingRowsAsync"/>).
    /// </summary>
    private async Task<RegisterResult> WriteAsync(string decisionId, string action, CancellationToken cancellationToken, Func<GovernanceAuditDbContext, CancellationToken, Task<RegisterResult>> work, GovernanceDecisionRecord? newRow = null)
    {
        using var limit = new CancellationTokenSource(_write.WriteTimeLimit);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, limit.Token);
        var token = linked.Token;
        GovernanceAuditWriteCoordinator.Turn? turn = null;
        var joined = false;
        var entered = false;
        try
        {
            await using var db = await _factory.CreateDbContextAsync(token).ConfigureAwait(false);
            turn = GovernanceAuditWriteCoordinator.TurnFor(db.Database.GetConnectionString());
            joined = turn.TryJoin(_write.MaxWaitingWrites);
            if (!joined)
            {
                _logger.LogError("The governance decision register has too many waiting writes. It did not {Action} decision {DecisionId}.", action, decisionId);
                return new RegisterResult(RegisterOutcome.Unavailable, null, AuditReasonCodes.RegisterBusy);
            }

            // A new row that cannot be written at once waits to be saved together with the others that wait, without a place in the queue for the turn.
            if (newRow is not null && _write.MaxRowsPerCommit > 1)
            {
                token.ThrowIfCancellationRequested();
                entered = turn.Rows.IsEmpty && turn.Gate.Wait(0, CancellationToken.None);
                if (!entered && await SaveWithWaitingRowsAsync(turn, newRow, token).ConfigureAwait(false))
                {
                    return new RegisterResult(RegisterOutcome.Saved, newRow, null);
                }
            }

            // Every other write, and a row whose shared save failed, waits for the turn and writes on its own.
            if (!entered)
            {
                await turn.Gate.WaitAsync(token).ConfigureAwait(false);
                entered = true;
            }

            var attempts = Math.Max(1, _write.MaxLockAttempts);
            for (var attempt = 1; ; attempt++)
            {
                var attemptClock = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    // The write turn is held, so the work itself is NOT cancelled by the time limit. SQLite runs synchronously, and cancelling a statement that has already run
                    // could report "not saved" for a row that IS stored. The limit applies to the wait for the turn and to the pause between tries.
                    return await work(db, CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex) when (attempt < attempts && GovernanceAuditWriteCoordinator.IsTransientLock(ex) && attemptClock.Elapsed <= _write.RetryOnlyIfFailedWithin && !token.IsCancellationRequested)
                {
                    _logger.LogWarning("The governance decision register met a short database lock while it tried to {Action} decision {DecisionId} (attempt {Attempt}, SQLite code {Code}). It will try again.",
                        action, decisionId, attempt, GovernanceAuditWriteCoordinator.SqliteCode(ex));
                    await Task.Delay(TimeSpan.FromTicks(_write.LockRetryPause.Ticks * attempt), token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (limit.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            _logger.LogError("The governance decision register ran out of its write time limit while it tried to {Action} decision {DecisionId}.", action, decisionId);
            return new RegisterResult(RegisterOutcome.Unavailable, null, AuditReasonCodes.RegisterWriteTimeout);
        }
        catch (Exception ex)
        {
            _logger.LogError("The governance decision register could not {Action} decision {DecisionId} ({ErrorType}, SQLite code {Code}).",
                action, decisionId, ex.GetType().Name, GovernanceAuditWriteCoordinator.SqliteCode(ex));
            return new RegisterResult(RegisterOutcome.Unavailable, null, AuditReasonCodes.RegisterUnavailable);
        }
        finally
        {
            if (entered)
            {
                turn!.Gate.Release();
            }

            if (joined)
            {
                turn!.Leave();
            }
        }
    }

    /// <summary>
    /// Queues one new row and waits for the commit that holds it. True: the row is committed. False: the shared commit failed, nothing was stored, and the caller
    /// writes the row on its own. The time limit (or the caller) can end the wait only while the row is still queued; it is then never saved. A row that the saver
    /// has taken is waited for, because only that commit knows whether it is stored.
    /// </summary>
    private async Task<bool> SaveWithWaitingRowsAsync(GovernanceAuditWriteCoordinator.Turn turn, GovernanceDecisionRecord record, CancellationToken token)
    {
        var row = new GovernanceAuditWriteCoordinator.WaitingRow(record);
        turn.Rows.Enqueue(row);
        StartSaving(turn);
        try
        {
            return await row.Stored.WaitAsync(token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            if (row.TryWithdraw())
            {
                throw;
            }

            return await row.Stored.ConfigureAwait(false);
        }
    }

    private void StartSaving(GovernanceAuditWriteCoordinator.Turn turn)
    {
        if (turn.TryStartSaving())
        {
            // Never on a caller's own thread: SQLite blocks, and a caller must not be held by other callers' rows past its own limit.
            _ = Task.Run(() => SaveWaitingRowsAsync(turn));
        }
    }

    /// <summary>
    /// The one saver of a file's waiting rows: takes the turn, saves the rows that wait in ONE transaction (all of them or none), gives the turn back, and repeats
    /// while rows wait. It never throws and it answers every row it takes. A duplicate, a conflict or a lock makes the shared save fail; each row is then written
    /// by its own caller, where those are handled for that row alone.
    /// </summary>
    private async Task SaveWaitingRowsAsync(GovernanceAuditWriteCoordinator.Turn turn)
    {
        try
        {
            while (!turn.Rows.IsEmpty)
            {
                await turn.Gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
                var rows = new List<GovernanceAuditWriteCoordinator.WaitingRow>();
                var stored = false;
                try
                {
                    while (rows.Count < _write.MaxRowsPerCommit && turn.Rows.TryDequeue(out var next))
                    {
                        if (next.TryTake())
                        {
                            rows.Add(next);
                        }
                    }

                    if (rows.Count > 0)
                    {
                        await using var db = await _factory.CreateDbContextAsync(CancellationToken.None).ConfigureAwait(false);
                        db.GovernanceDecisionRecords.AddRange(rows.Select(r => r.Record));
                        await db.SaveChangesAsync(CancellationToken.None).ConfigureAwait(false);
                        stored = true;
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogWarning("The governance decision register could not save {Count} waiting decisions together ({ErrorType}, SQLite code {Code}). Each one is now saved on its own.",
                        rows.Count, ex.GetType().Name, GovernanceAuditWriteCoordinator.SqliteCode(ex));
                }
                finally
                {
                    turn.Gate.Release();
                    foreach (var row in rows)
                    {
                        row.Answer(stored);
                    }
                }
            }
        }
        finally
        {
            turn.StopSaving();
            if (!turn.Rows.IsEmpty)
            {
                StartSaving(turn); // a row was queued after the last look
            }
        }
    }

    public async Task<RegisterResult> UpdateStatusAsync(string governanceDecisionId, LedgerPersistenceStatus expected, LedgerPersistenceStatus next, string? reasonCode, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(governanceDecisionId);
        if (!LedgerStatusTransitions.IsAllowed(expected, next))
        {
            return new RegisterResult(RegisterOutcome.StatusRefused, null, AuditReasonCodes.StatusMoveRefused);
        }

        return await WriteAsync(governanceDecisionId, "update", cancellationToken, async (db, ct) =>
        {
            var now = _time.GetUtcNow();
            LedgerPersistenceStatus? finalResult = LedgerStatusTransitions.IsFinalResult(next) ? next : null;
            var attemptIncrement = next == LedgerPersistenceStatus.AttemptPending ? 1 : 0;

            var changed = await db.GovernanceDecisionRecords
                .Where(r => r.GovernanceDecisionId == governanceDecisionId && r.LatestPersistenceStatus == expected)
                .ExecuteUpdateAsync(set => set
                    .SetProperty(r => r.LatestPersistenceStatus, next)
                    .SetProperty(r => r.InitialPersistenceStatus, r => r.InitialPersistenceStatus ?? finalResult)
                    .SetProperty(r => r.LastReasonCode, reasonCode)
                    .SetProperty(r => r.LastUpdatedAt, now)
                    .SetProperty(r => r.AttemptCount, r => r.AttemptCount + attemptIncrement), ct).ConfigureAwait(false);

            var row = await db.GovernanceDecisionRecords.AsNoTracking()
                .FirstOrDefaultAsync(r => r.GovernanceDecisionId == governanceDecisionId, ct).ConfigureAwait(false);
            if (row is null)
            {
                return new RegisterResult(RegisterOutcome.NotFound, null, AuditReasonCodes.DecisionNotFound);
            }

            return changed == 1
                ? new RegisterResult(RegisterOutcome.Saved, row, null)
                : new RegisterResult(RegisterOutcome.StatusRefused, row, AuditReasonCodes.StatusMoveRefused);
        }).ConfigureAwait(false);
    }

    public async Task<GovernanceDecisionRecord?> FindAsync(string governanceDecisionId, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(governanceDecisionId);
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.GovernanceDecisionRecords.AsNoTracking()
            .FirstOrDefaultAsync(r => r.GovernanceDecisionId == governanceDecisionId, cancellationToken).ConfigureAwait(false);
    }

    public async Task<IReadOnlyList<GovernanceDecisionRecord>> ListAsync(CancellationToken cancellationToken)
    {
        await using var db = await _factory.CreateDbContextAsync(cancellationToken).ConfigureAwait(false);
        return await db.GovernanceDecisionRecords.AsNoTracking().OrderBy(r => r.Id).ToListAsync(cancellationToken).ConfigureAwait(false);
    }

    public Task<RegisterResult> ConfirmCheckpointAsync(string governanceDecisionId, string checkpointReference, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(governanceDecisionId);
        ArgumentException.ThrowIfNullOrWhiteSpace(checkpointReference);
        return WriteAsync(governanceDecisionId, "confirm the checkpoint of", cancellationToken, async (db, ct) =>
        {
            var changed = await db.GovernanceDecisionRecords
                .Where(r => r.GovernanceDecisionId == governanceDecisionId && r.LatestPersistenceStatus == LedgerPersistenceStatus.Persisted && r.ConfirmedCheckpointReference == null)
                .ExecuteUpdateAsync(set => set.SetProperty(r => r.ConfirmedCheckpointReference, checkpointReference), ct).ConfigureAwait(false);
            var row = await db.GovernanceDecisionRecords.AsNoTracking().FirstOrDefaultAsync(r => r.GovernanceDecisionId == governanceDecisionId, ct).ConfigureAwait(false);
            return row is null ? new RegisterResult(RegisterOutcome.NotFound, null, AuditReasonCodes.DecisionNotFound)
                : changed == 1 ? new RegisterResult(RegisterOutcome.Saved, row, null)
                : row.ConfirmedCheckpointReference == checkpointReference ? new RegisterResult(RegisterOutcome.Duplicate, row, null)
                : new RegisterResult(RegisterOutcome.StatusRefused, row, AuditReasonCodes.StatusMoveRefused);
        });
    }
}
