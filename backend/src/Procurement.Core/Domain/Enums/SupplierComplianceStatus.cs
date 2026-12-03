namespace Procurement.Core.Domain.Enums;

/// <summary>Whether a supplier is cleared to be used on orders.</summary>
public enum SupplierComplianceStatus
{
    Pending,
    Approved,
    Suspended,
    Blocked,
}
