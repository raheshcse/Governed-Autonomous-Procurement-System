namespace Procurement.Core.Domain.Entities;

/// <summary>One product and quantity on an order. Stores a price snapshot so later price changes do not alter the order.</summary>
public class OrderLine
{
    public int Id { get; set; }

    public int OrderId { get; set; }
    public Order Order { get; set; } = null!;

    public int ProductId { get; set; }
    public Product Product { get; set; } = null!;

    /// <summary>Whole units (version 1 has no fractional quantities). Must be greater than 0.</summary>
    public int Quantity { get; set; }

    /// <summary>The product's unit price, in cents, at the moment the line was added.</summary>
    public long UnitPriceCentsSnapshot { get; set; }

    /// <summary>Quantity multiplied by the price snapshot, in cents.</summary>
    public long LineTotalCents { get; set; }
}
