using System.Collections.Concurrent;
using Microsoft.Data.Sqlite;

namespace Procurement.Infrastructure.GovernanceAudit;

/// <summary>How long the register may spend on one write (waiting for its turn plus doing the work, including retries). It is a limit, never "wait forever".</summary>
public sealed class GovernanceRegisterWriteOptions
{
    /// <summary>
    /// The longest one register write may wait for its turn. Default 30 seconds. No request waits this long: the recorder answers after its own limit (at most 1.5 seconds by
    /// default) and says that the result is not known yet. The longer limit only means that in a burst the row arrives late instead of never. Waiting blocks no thread.
    /// </summary>
    public TimeSpan WriteTimeLimit { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How many writes may wait for their turn at once, per database file. One more is refused at once and reported as not recorded, so a long burst cannot fill the memory with
    /// waiting rows. Default 1000: more than one file can save within <see cref="WriteTimeLimit"/> on a slow disk.
    /// </summary>
    public int MaxWaitingWrites { get; set; } = 1000;

    /// <summary>How many times a write is tried when SQLite reports a short lock (SQLITE_BUSY or SQLITE_LOCKED). Default 2 (one retry): SQLite has already waited its own 1 second before it reports BUSY, so more tries only make the caller wait longer.</summary>
    public int MaxLockAttempts { get; set; } = 2;

    /// <summary>A failed try is only repeated if it failed quickly, within this time. A try that already waited SQLite's whole 1 second was not a short lock: the lock is still held, so a second wait would only make the caller wait longer. Default 500 ms.</summary>
    public TimeSpan RetryOnlyIfFailedWithin { get; set; } = TimeSpan.FromMilliseconds(500);

    /// <summary>The pause before the next try when SQLite reports a short lock. It grows with each try. Default 25 ms.</summary>
    public TimeSpan LockRetryPause { get; set; } = TimeSpan.FromMilliseconds(25);
}

/// <summary>
/// Gives the audit register ONE writer at a time per database file inside this process.
/// Why: SQLite allows one writer per file. Without this, 20 simultaneous saves each open a connection and queue inside SQLite's own busy handler. That handler is a
/// fixed timeout (1 second). It is not a fair queue: it polls with growing sleeps, so an unlucky waiter can starve. Microsoft.Data.Sqlite is synchronous underneath,
/// so each waiting save also blocks a thread-pool thread. The audit file is in WAL mode (EF's Migrate leaves it so) with synchronous=FULL, and every commit syncs the disk.
/// On a slow commit (a Windows disk, antivirus) the saves took longer in total than the 1 second wait, and the last ones failed with SQLITE_BUSY (code 5).
/// This was reproduced on Linux with a deliberate 70 ms commit hold; the Windows commit time itself has not been measured. Here the waiting is asynchronous
/// (no thread is blocked), in order, and bounded by <see cref="GovernanceRegisterWriteOptions.WriteTimeLimit"/>.
/// Limits: the turn is per process and per full file path. Another process, or a second spelling of the same path (short names, links), falls back to SQLite's own 1 second wait.
/// Capacity is about one save per commit time (about 14 per second at 70 ms), and each decision makes up to three writes when a ledger writer exists.
/// SQLite's own busy timeout is kept as the second line of defence for other processes and for readers.
/// </summary>
public static class GovernanceAuditWriteCoordinator
{
    /// <summary>The one write turn of a database file, and how many writes hold it or wait for it.</summary>
    internal sealed class Turn
    {
        private int _pending;

        internal SemaphoreSlim Gate { get; } = new(1, 1);

        internal int Pending => Volatile.Read(ref _pending);

        /// <summary>False when too many writes are waiting already. Every true needs one <see cref="Leave"/>.</summary>
        internal bool TryJoin(int maxWaiting)
        {
            if (Interlocked.Increment(ref _pending) <= Math.Max(1, maxWaiting) + 1) // the one that is writing does not wait
            {
                return true;
            }

            Leave();
            return false;
        }

        internal void Leave() => Interlocked.Decrement(ref _pending);
    }

    private static readonly ConcurrentDictionary<string, Turn> Turns = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// Waits until no write to this file is running or waiting, at most <paramref name="limit"/>. For a normal stop of the application: a response may already have said "not known"
    /// for a row that is still in the queue. Returns how many writes were left. A killed process cannot do this.
    /// </summary>
    public static async Task<int> WaitUntilIdleAsync(string? connectionString, TimeSpan limit, CancellationToken cancellationToken = default)
    {
        var turn = TurnFor(connectionString);
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (turn.Pending > 0 && clock.Elapsed < limit && !cancellationToken.IsCancellationRequested)
        {
            await Task.Delay(20, CancellationToken.None).ConfigureAwait(false);
        }

        return turn.Pending;
    }

    internal static Turn TurnFor(string? connectionString)
    {
        string key;
        try
        {
            var source = new SqliteConnectionStringBuilder(connectionString ?? string.Empty).DataSource;
            key = string.IsNullOrWhiteSpace(source) ? (connectionString ?? string.Empty) : Path.GetFullPath(source);
        }
        catch (Exception)
        {
            key = connectionString ?? string.Empty;
        }

        return Turns.GetOrAdd(key, _ => new Turn());
    }

    /// <summary>True for the short, retryable lock errors: SQLITE_BUSY (5) and SQLITE_LOCKED (6), also when wrapped by EF.</summary>
    internal static bool IsTransientLock(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException!)
        {
            if (e is SqliteException { SqliteErrorCode: 5 or 6 })
            {
                return true;
            }

            if (e.InnerException is null)
            {
                break;
            }
        }

        return false;
    }

    internal static int? SqliteCode(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException!)
        {
            if (e is SqliteException s)
            {
                return s.SqliteErrorCode;
            }

            if (e.InnerException is null)
            {
                break;
            }
        }

        return null;
    }
}
