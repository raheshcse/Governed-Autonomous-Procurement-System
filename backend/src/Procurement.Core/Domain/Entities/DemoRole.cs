using Procurement.Core.Domain.Enums;

namespace Procurement.Core.Domain.Entities;

/// <summary>
/// A role the demo user can switch into (for example "Parts Manager" or "Governance Officer").
/// This is a simulation aid, NOT real authentication.
/// </summary>
public class DemoRole
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DemoRoleKind Kind { get; set; } = DemoRoleKind.Approver;

    /// <summary>Position in the approval hierarchy (1 = lowest). Null for exception roles.</summary>
    public int? Rank { get; set; }

    /// <summary>Largest order total, in cents, this role may approve. Null for exception roles.</summary>
    public long? MaxApprovalCents { get; set; }
}
