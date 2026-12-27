namespace Procurement.Api.GovernanceAudit;

/// <summary>Time limits for the audit step. Section "GovernanceAudit" in configuration. The audit step never delays a response longer than <see cref="TotalLimit"/>.</summary>
public sealed class GovernanceAuditOptions
{
    public const string SectionName = "GovernanceAudit";

    /// <summary>One total limit for the register save and any ledger attempt together. Default 2 seconds.</summary>
    public TimeSpan TotalLimit { get; set; } = TimeSpan.FromSeconds(2);

    /// <summary>The part of the total limit the register save may use. Default 1.5 seconds.</summary>
    public TimeSpan RegisterLimit { get; set; } = TimeSpan.FromMilliseconds(1500);
}
