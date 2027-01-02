using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Procurement.Core.Audit;
using Procurement.Infrastructure.GovernanceAudit;

namespace Procurement.Infrastructure.Tests.GovernanceAudit;

/// <summary>
/// Tests that time the register. They run on their own, after the other tests of this project: next to them, a garbage collection or a lack of free threads that other tests
/// cause holds every caller up for a second or more, and the time then says nothing about the register. It does not keep other processes on the machine quiet.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class TimedRegisterCollection
{
    public const string Name = "Timed register";
}

/// <summary>
/// New rows that wait for the write turn are saved in one transaction. These tests hold a commit open, so which rows wait together is fixed and not left to timing.
/// </summary>
[Collection(TimedRegisterCollection.Name)]
public class DbGovernanceDecisionRegisterSharedCommitTests : IDisposable
{
    /// <summary>Notes how many rows each commit carries, and lets a test hold or fail a commit.</summary>
    private sealed class Commits : SaveChangesInterceptor
    {
        private readonly List<int> _sizes = new();

        public Func<int, int, Task> OnSaving { get; set; } = (_, _) => Task.CompletedTask;

        public int[] Sizes
        {
            get
            {
                lock (_sizes)
                {
                    return _sizes.ToArray();
                }
            }
        }

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var rows = eventData.Context!.ChangeTracker.Entries().Count(e => e.State == EntityState.Added);
            int number;
            lock (_sizes)
            {
                _sizes.Add(rows);
                number = _sizes.Count;
            }

            await OnSaving(number, rows);
            return result;
        }
    }

    private sealed class Factory(DbContextOptions<GovernanceAuditDbContext> options) : IDbContextFactory<GovernanceAuditDbContext>
    {
        public GovernanceAuditDbContext CreateDbContext() => new(options);
    }

    private readonly AuditTestEnvironment _env = new();
    private readonly Commits _commits = new();
    private readonly Factory _factory;

    public DbGovernanceDecisionRegisterSharedCommitTests()
    {
        _env.MigrateAudit();
        _factory = new Factory(new DbContextOptionsBuilder<GovernanceAuditDbContext>().UseSqlite(_env.AuditConnection).AddInterceptors(_commits).Options);
    }

    public void Dispose()
    {
        _env.Dispose();
        GC.SuppressFinalize(this);
    }

    private DbGovernanceDecisionRegister Register(GovernanceRegisterWriteOptions? options = null) => new(_factory, writeOptions: options);

    private static TaskCompletionSource Signal() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>Starts one save and keeps its commit open until the returned signal is set, so that every save started after it has to wait.</summary>
    private (Task<RegisterResult> First, TaskCompletionSource Release) HoldTheTurn(DbGovernanceDecisionRegister register)
    {
        var release = Signal();
        _commits.OnSaving = (number, _) => number == 1 ? release.Task : Task.CompletedTask;
        return (register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None), release);
    }

    private static List<Task<RegisterResult>> Save(DbGovernanceDecisionRegister register, IEnumerable<GovernanceDecisionRecord> records, CancellationToken cancellationToken = default) =>
        records.Select(r => register.RecordAsync(r, cancellationToken)).ToList();

    private static List<GovernanceDecisionRecord> Distinct(int n) => Enumerable.Range(0, n).Select(_ => AuditTestEnvironment.Record()).ToList();

    private async Task<HashSet<string>> StoredIdsAsync()
    {
        await using var db = _env.Factory().CreateDbContext();
        return (await db.GovernanceDecisionRecords.Select(r => r.GovernanceDecisionId).ToListAsync()).ToHashSet();
    }

    [Fact]
    public async Task Rows_that_wait_together_are_saved_in_one_commit_and_each_is_stored_once()
    {
        var register = Register();
        var (first, release) = HoldTheTurn(register);
        var records = Distinct(49);
        var waiting = Save(register, records);
        release.SetResult();

        var results = await Task.WhenAll(waiting.Prepend(first));

        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.Equal(new[] { 1, 49 }, _commits.Sizes);
        Assert.Equal(50, await _env.CountRowsAsync());
        Assert.Equal(50, results.Select(r => r.Record!.Id).Distinct().Count());
    }

    // The defect this guards: with one commit per row, the fiftieth of fifty decisions waits for fifty commits (5 seconds here), far past the 1.5 seconds the
    // recorder waits, and is reported Unconfirmed although nothing is wrong. Together they need only a few commits.
    [Fact]
    public async Task Fifty_decisions_at_once_are_each_answered_within_the_usual_limit_when_every_commit_is_slow()
    {
        var register = Register();
        await register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None); // the first use builds the database model
        _commits.OnSaving = (_, _) => Task.Delay(100);
        var records = Distinct(50);
        var paused = GC.GetTotalPauseDuration();
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var timed = await Task.WhenAll(records.Select(r => Task.Run(async () =>
        {
            var result = await register.RecordAsync(r, CancellationToken.None);
            return (result, clock.Elapsed);
        })));

        Assert.All(timed, t => Assert.Equal(RegisterOutcome.Saved, t.result.Outcome));
        // Only for the message: were there too many commits, or did the whole process stand still?
        var details = $"{_commits.Sizes.Length - 1} commits, the largest with {_commits.Sizes.Max()} rows; garbage collection held the process up for {(GC.GetTotalPauseDuration() - paused).TotalMilliseconds:F0} ms";
        Assert.All(timed, t => Assert.True(t.Elapsed < TimeSpan.FromSeconds(1.5), $"answered after {t.Elapsed.TotalMilliseconds:F0} ms ({details})"));
        Assert.Equal(51, await _env.CountRowsAsync());
    }

    [Fact]
    public async Task One_commit_never_carries_more_than_the_set_number_of_rows()
    {
        var register = Register(new GovernanceRegisterWriteOptions { MaxRowsPerCommit = 10 });
        var (first, release) = HoldTheTurn(register);
        var waiting = Save(register, Distinct(25));
        release.SetResult();

        var results = await Task.WhenAll(waiting.Prepend(first));

        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.Equal(new[] { 1, 10, 10, 5 }, _commits.Sizes);
        Assert.Equal(26, await _env.CountRowsAsync());
    }

    [Fact]
    public async Task A_repeated_decision_among_the_waiting_rows_gives_no_second_row_and_does_not_cost_the_others_theirs()
    {
        var register = Register();
        var (first, release) = HoldTheTurn(register);
        var id = Guid.NewGuid().ToString("D");
        var others = Distinct(5);
        var records = others.Concat(new[]
        {
            AuditTestEnvironment.Record(id, preparedRecords: "[{\"v\":1}]"),
            AuditTestEnvironment.Record(id, preparedRecords: "[{\"v\":1}]"),
            AuditTestEnvironment.Record(id, preparedRecords: "[{\"v\":2}]"),
        }).ToList();
        var waiting = Save(register, records);
        release.SetResult();

        await first;
        var results = await Task.WhenAll(waiting);

        Assert.All(results.Take(5), r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        // Which of the three is written first is not fixed. Exactly one is stored; each other one is told it is a repeat of it, or that it disagrees with it.
        var repeated = results.Skip(5).Select(r => r.Outcome).ToList();
        Assert.Single(repeated, RegisterOutcome.Saved);
        Assert.All(repeated, o => Assert.Contains(o, new[] { RegisterOutcome.Saved, RegisterOutcome.Duplicate, RegisterOutcome.Conflict }));
        Assert.Contains(RegisterOutcome.Conflict, repeated); // the three never all agree
        Assert.Equal(7, await _env.CountRowsAsync());
    }

    [Fact]
    public async Task When_the_shared_commit_fails_every_row_is_saved_on_its_own()
    {
        var register = Register();
        var release = Signal();
        _commits.OnSaving = (number, rows) => number == 1 ? release.Task : rows > 1 ? throw new IOException("the disk failed") : Task.CompletedTask;
        var first = register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        var records = Distinct(6);
        var waiting = Save(register, records);
        release.SetResult();

        var results = await Task.WhenAll(waiting.Prepend(first));

        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        Assert.Equal(new[] { 1, 6, 1, 1, 1, 1, 1, 1 }, _commits.Sizes);
        Assert.Equal(7, await _env.CountRowsAsync());
    }

    [Fact]
    public async Task When_every_commit_fails_no_caller_is_told_its_row_is_saved()
    {
        var register = Register();
        var release = Signal();
        _commits.OnSaving = (number, _) => number == 1 ? release.Task : throw new IOException("the disk failed");
        var first = register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        var waiting = Save(register, Distinct(6));
        release.SetResult();

        await first;
        var results = await Task.WhenAll(waiting);

        Assert.All(results, r => Assert.Equal(RegisterOutcome.Unavailable, r.Outcome));
        Assert.Equal(1, await _env.CountRowsAsync());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_row_whose_caller_stopped_waiting_is_never_stored_later(bool timeLimit)
    {
        var (first, release) = HoldTheTurn(Register());
        using var caller = new CancellationTokenSource();
        var givenUp = Distinct(3);
        var kept = Distinct(3);
        var givingUp = Register(timeLimit ? new GovernanceRegisterWriteOptions { WriteTimeLimit = TimeSpan.FromMilliseconds(200) } : null);
        var lost = Save(givingUp, givenUp, caller.Token);
        var waiting = Save(Register(), kept);
        if (!timeLimit)
        {
            await caller.CancelAsync();
        }

        var lostResults = await Task.WhenAll(lost); // they answer while the first commit is still open
        release.SetResult();
        var results = await Task.WhenAll(waiting.Prepend(first));

        Assert.All(lostResults, r => Assert.Equal(RegisterOutcome.Unavailable, r.Outcome));
        Assert.All(lostResults, r => Assert.Equal(timeLimit ? AuditReasonCodes.RegisterWriteTimeout : AuditReasonCodes.RegisterUnavailable, r.ReasonCode));
        Assert.All(results, r => Assert.Equal(RegisterOutcome.Saved, r.Outcome));
        var stored = await StoredIdsAsync();
        Assert.Equal(4, stored.Count);
        Assert.DoesNotContain(givenUp, r => stored.Contains(r.GovernanceDecisionId));
    }

    [Fact]
    public async Task A_row_that_is_already_in_a_commit_is_reported_as_it_ends_up_even_if_its_caller_gives_up()
    {
        var register = Register();
        var releaseFirst = Signal();
        var releaseShared = Signal();
        var sharedStarted = Signal();
        _commits.OnSaving = (number, _) =>
        {
            if (number == 1)
            {
                return releaseFirst.Task;
            }

            sharedStarted.TrySetResult();
            return releaseShared.Task;
        };
        var first = register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        var carrier = register.RecordAsync(AuditTestEnvironment.Record(), CancellationToken.None);
        using var caller = new CancellationTokenSource();
        var record = AuditTestEnvironment.Record();
        var carried = register.RecordAsync(record, caller.Token);
        releaseFirst.SetResult();
        await sharedStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));

        await caller.CancelAsync();
        Assert.False(carried.IsCompleted); // nobody knows yet whether it is stored, so no answer yet
        releaseShared.SetResult();

        Assert.Equal(RegisterOutcome.Saved, (await carried).Outcome);
        await Task.WhenAll(first, carrier);
        Assert.Equal(new[] { 1, 2 }, _commits.Sizes);
        Assert.Contains(record.GovernanceDecisionId, await StoredIdsAsync());
    }
}
