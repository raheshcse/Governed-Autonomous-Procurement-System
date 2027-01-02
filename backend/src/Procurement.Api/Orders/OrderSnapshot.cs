using System.Text;
using AuditLedger.Format;
using Procurement.Core.Domain.Entities;

namespace Procurement.Api.Orders;

/// <summary>Things about a submitted order that have no column of their own. Stored as JSON in <see cref="Order.ContextJson"/>, and hashed with the rest.</summary>
public sealed record OrderContext(string ConversationId, string OriginalRequest, string Sku, string ProductName, string UnitOfMeasure, string? Deadline);

/// <summary>
/// The canonical form of an order and its SHA-256 hash. Everything that matters to an approver is in it; status and timestamps are not. A decision names this hash, so it
/// cannot be moved to another order or survive a change of this one.
/// </summary>
public static class OrderSnapshot
{
    public const string Schema = "order-snapshot/1";

    public static string Canonical(Order order)
    {
        ArgumentNullException.ThrowIfNull(order);
        var body = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["schema"] = Schema,
            ["orderNumber"] = order.OrderNumber,
            ["version"] = order.Version,
            ["requesterUserId"] = order.RequesterUserId,
            ["recommendationId"] = order.RecommendationId,
            ["industryCode"] = order.IndustryCode,
            ["categoryName"] = order.CategoryName,
            ["itemDescription"] = order.ItemDescription,
            ["department"] = order.Department,
            ["costCentreCode"] = order.CostCentreCode,
            ["supplierId"] = order.SupplierId,
            ["supplierName"] = order.SupplierName,
            ["currency"] = order.Currency,
            ["totalCents"] = order.TotalCents,
            ["purpose"] = order.Purpose,
            ["context"] = order.ContextJson,
            ["lines"] = order.Lines.OrderBy(l => l.ProductId).Select(object? (l) => new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["productId"] = l.ProductId, ["quantity"] = l.Quantity, ["unitPriceCents"] = l.UnitPriceCentsSnapshot, ["lineTotalCents"] = l.LineTotalCents,
            }).ToList(),
        };
        return CanonicalJson.Text(body);
    }

    public static string Hash(Order order) => Hashing.Sha256Hex(Encoding.ASCII.GetBytes(Canonical(order)));

    /// <summary>True if the stored order still has the content that its hash was made from, and its own sums add up.</summary>
    public static bool IsIntact(Order order)
    {
        try
        {
            return order.Lines.Count > 0
                && order.Lines.All(l => l.Quantity > 0 && l.LineTotalCents == checked(l.Quantity * l.UnitPriceCentsSnapshot))
                && order.TotalCents == order.Lines.Sum(l => l.LineTotalCents)
                && string.Equals(order.ContentHash, Hash(order), StringComparison.Ordinal);
        }
        catch (Exception ex) when (ex is OverflowException or StrictFormatException)
        {
            return false;
        }
    }
}
