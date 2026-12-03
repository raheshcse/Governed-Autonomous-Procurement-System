using Procurement.Core.Domain.Enums;

namespace Procurement.Core.Domain.Entities;

/// <summary>A company that supplies products.</summary>
public class Supplier
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public SupplierComplianceStatus ComplianceStatus { get; set; } = SupplierComplianceStatus.Pending;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    public List<Product> Products { get; set; } = new();
}
