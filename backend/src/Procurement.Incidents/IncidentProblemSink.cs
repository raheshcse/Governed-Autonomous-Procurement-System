using System.Threading.Channels;
using Procurement.Core.Audit;

namespace Procurement.Incidents;

/// <summary>
/// Takes problems from the request path and records them on its own thread. A full queue, a locked file or a broken log can only lose an incident line, which is counted and
/// passed to a callback for the application log; it can never slow down or fail a request. The same problem is written at most once per interval, with the number of times it was seen.
/// </summary>
public sealed class IncidentProblemSink : IAuditProblemSink, IAsyncDisposable, IDisposable
{
    private readonly IncidentLog _log;
    private readonly string? _ledgerId;
    private readonly Action<string> _onFailure;
    private readonly TimeProvider _time;
    private readonly TimeSpan _interval;
    private readonly Channel<AuditProblem> _queue = Channel.CreateBounded<AuditProblem>(new BoundedChannelOptions(256) { SingleReader = true });
    private readonly Dictionary<(string, string), (DateTimeOffset Last, long Held, AuditProblem Problem)> _recent = [];
    private readonly Task _worker;
    private long _lost;

    public IncidentProblemSink(IncidentLog log, string? ledgerId, Action<string>? onFailure = null, TimeProvider? time = null, TimeSpan? interval = null)
    {
        _log = log;
        _ledgerId = ledgerId;
        _onFailure = onFailure ?? (_ => { });
        _time = time ?? TimeProvider.System;
        _interval = interval ?? TimeSpan.FromMinutes(1);
        _worker = Task.Run(WorkAsync);
    }

    /// <summary>Problems that could not be recorded.</summary>
    public long Lost => Interlocked.Read(ref _lost);

    /// <summary>True while the log cannot be written: the last try failed. Problems are kept and tried again after the interval.</summary>
    public bool IsFailing { get; private set; }

    public void Report(AuditProblem problem)
    {
        if (problem is null || !_queue.Writer.TryWrite(problem))
        {
            Interlocked.Increment(ref _lost);
        }
    }

    private async Task WorkAsync()
    {
        while (true)
        {
            var more = _queue.Reader.WaitToReadAsync().AsTask();
            while (await Task.WhenAny(more, Task.Delay(_interval)).ConfigureAwait(false) != more)
            {
                RetryHeld(); // nothing new came, but something may still wait: the log was not usable, or a problem was seen again within the interval
            }

            if (!await more.ConfigureAwait(false))
            {
                break;
            }

            while (_queue.Reader.TryRead(out var problem))
            {
                Take(problem);
            }

            RetryHeld(); // also while other problems keep coming
        }

        foreach (var (_, held, problem) in _recent.Values.Where(v => v.Held > 0))
        {
            if (!Write(problem, held))
            {
                Interlocked.Add(ref _lost, held); // the last chance is gone
            }
        }
    }

    private void Take(AuditProblem problem)
    {
        var key = (problem.Code, problem.Component);
        var now = _time.GetUtcNow();
        if (_recent.TryGetValue(key, out var r) && now - r.Last < _interval)
        {
            _recent[key] = r with { Held = r.Held + 1, Problem = problem };
            return;
        }

        var held = _recent.TryGetValue(key, out var h) ? h.Held : 0;
        _recent[key] = Write(problem, held + 1) ? (now, 0, problem) : (now, held + 1, problem);
    }

    private void RetryHeld()
    {
        var now = _time.GetUtcNow();
        foreach (var (key, (last, held, problem)) in _recent.Where(p => p.Value.Held > 0 && now - p.Value.Last >= _interval).ToList())
        {
            _recent[key] = (now, Write(problem, held) ? 0 : held, problem);
        }
    }

    private bool Write(AuditProblem problem, long occurrences)
    {
        try
        {
            _log.Report(problem.Code, problem.Component, _ledgerId, problem.GovernanceDecisionId, occurrences);
            IsFailing = false;
            return true;
        }
        catch (Exception ex)
        {
            IsFailing = true;
            try
            {
                _onFailure(ex.GetType().Name);
            }
            catch
            {
                // Reporting a failure must not fail either.
            }

            return false;
        }
    }

    public async ValueTask DisposeAsync()
    {
        _queue.Writer.TryComplete();
        await _worker.ConfigureAwait(false);
    }

    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _worker.Wait(TimeSpan.FromSeconds(5));
    }
}
