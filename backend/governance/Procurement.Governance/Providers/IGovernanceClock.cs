namespace Procurement.Governance.Providers;

/// <summary>The time source for governance. Injectable so freshness rules are deterministic in tests.</summary>
public interface IGovernanceClock
{
    /// <summary>The current time.</summary>
    DateTimeOffset UtcNow { get; }
}
