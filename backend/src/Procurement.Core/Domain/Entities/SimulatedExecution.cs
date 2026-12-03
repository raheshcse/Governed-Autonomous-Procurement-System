namespace Procurement.Core.Domain.Entities;

/// <summary>
/// Proof that an order was "executed" in SIMULATION. No real purchase ever happens.
/// There can be at most one per order (enforced by a unique index).
/// </summary>
public class SimulatedExecution
{
    public int Id { get; set; }

    public int OrderId { get; set; }
    public Order Order { get; set; } = null!;

    public int OrderVersion { get; set; }

    /// <summary>A made-up reference number for the simulated purchase.</summary>
    public string SimulationReference { get; set; } = string.Empty;

    public DateTime ExecutedAtUtc { get; set; } = DateTime.UtcNow;
}
