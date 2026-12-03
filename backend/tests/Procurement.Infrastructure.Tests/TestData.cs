using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;

namespace Procurement.Infrastructure.Tests;

/// <summary>Small helpers that build valid entities for tests. This is test-only data, not seed data.</summary>
public static class TestData
{
    public static Supplier Supplier(string name = "Test Supplier") =>
        new() { Name = name, ComplianceStatus = SupplierComplianceStatus.Approved };

    public static ProductCategory Category(string name = "General") =>
        new() { Name = name };

    public static Product Product(ProductCategory category, Supplier supplier, string sku = "SKU-001", long priceCents = 1000) =>
        new()
        {
            Sku = sku,
            Name = "Test product",
            Description = "A product used in a test",
            Category = category,
            Supplier = supplier,
            UnitOfMeasure = "each",
            UnitPriceCents = priceCents,
        };

    public static Order Order(string orderNumber = "PO-000001") =>
        new() { OrderNumber = orderNumber, Purpose = "Test order" };

    public static OrderLine Line(Product product, int quantity = 2, long unitPriceCents = 1000) =>
        new()
        {
            Product = product,
            Quantity = quantity,
            UnitPriceCentsSnapshot = unitPriceCents,
            LineTotalCents = quantity * unitPriceCents,
        };

    public static DemoRole Role(string name = "Parts Manager") =>
        new() { Name = name, Kind = DemoRoleKind.Approver, Rank = 1, MaxApprovalCents = 200_000 };
}
