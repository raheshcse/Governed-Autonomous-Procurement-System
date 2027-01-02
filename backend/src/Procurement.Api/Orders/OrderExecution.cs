using Procurement.Core.Domain.Entities;

namespace Procurement.Api.Orders;

/// <summary>What a simulated execution gives back: a made-up reference, or a short reason why it failed.</summary>
public sealed record SimulationResult(bool Succeeded, string? Reference, string? FailureCode);

/// <summary>
/// The execution step. It is a SIMULATION only: there is no supplier connection, no payment and no network call anywhere behind it. It is an interface so that the
/// handling of a failed execution can be tested.
/// </summary>
public interface ISimulatedExecutor
{
    Task<SimulationResult> ExecuteAsync(Order order, CancellationToken cancellationToken);
}

public sealed class SimulatedExecutor : ISimulatedExecutor
{
    public Task<SimulationResult> ExecuteAsync(Order order, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(order);
        return Task.FromResult(new SimulationResult(true, $"SIM-{order.OrderNumber}-V{order.Version}", null));
    }
}

/// <summary>One order decision at a time in this process, so that two approvals cannot both see the same remaining budget. One instance of the API is assumed.</summary>
public sealed class OrderDecisionTurn : IDisposable
{
    private readonly SemaphoreSlim _turn = new(1, 1);

    public async Task<IDisposable> TakeAsync(CancellationToken cancellationToken)
    {
        if (!await _turn.WaitAsync(TimeSpan.FromSeconds(30), cancellationToken))
        {
            throw new OrderRefusedException("BUSY", "Another order is being processed. Try again in a moment.", StatusCodes.Status503ServiceUnavailable);
        }

        return new Held(_turn);
    }

    public void Dispose() => _turn.Dispose();

    private sealed class Held(SemaphoreSlim turn) : IDisposable
    {
        private SemaphoreSlim? _turn = turn;

        public void Dispose() => Interlocked.Exchange(ref _turn, null)?.Release();
    }
}
