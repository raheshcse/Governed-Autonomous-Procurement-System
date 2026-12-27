namespace Procurement.Identity;

/// <summary>
/// Identities of parts of the system, as opposed to people. They are names that evidence can point to, not accounts: there is no password, role, scope, session or user row,
/// so none of them can sign in or approve anything. Before the agent acts on its own, it needs an authenticated identity with its own rights.
/// </summary>
public static class SystemIdentities
{
    /// <summary>The AI procurement agent.</summary>
    public const string ProcurementAgent = "system:procurement-agent";
}
