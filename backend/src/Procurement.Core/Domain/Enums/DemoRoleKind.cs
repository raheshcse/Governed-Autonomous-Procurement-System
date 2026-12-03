namespace Procurement.Core.Domain.Enums;

/// <summary>Approver roles sit in the approval hierarchy; exception roles do special jobs and never approve orders.</summary>
public enum DemoRoleKind
{
    Approver,
    Exception,
}
