using Procurement.Governance.Providers;

namespace Procurement.Governance.Execution;

/// <summary>The real clock. Tests use a fixed clock instead.</summary>
public sealed class SystemGovernanceClock : IGovernanceClock
{
    /// <inheritdoc />
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
}
