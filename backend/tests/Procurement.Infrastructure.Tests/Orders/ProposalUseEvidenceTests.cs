using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Orders;
using static Procurement.Infrastructure.Tests.Stock.StockTestData;

namespace Procurement.Infrastructure.Tests.Orders;

/// <summary>Which orders were made from a recommendation, and the database's own guard against a second one.</summary>
public sealed class ProposalUseEvidenceTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private async Task<int> AddOrderAsync(string number, string? recommendation, OrderStatus status = OrderStatus.PendingApproval)
    {
        await using var context = _db.CreateContext();
        var order = new Order { OrderNumber = number, RecommendationId = recommendation, Status = status, ContentHash = "hash", Purpose = "test" };
        context.Orders.Add(order);
        await context.SaveChangesAsync();
        return order.Id;
    }

    private async Task<IReadOnlyList<string>> UseAsync(string recommendation, int? evaluated = null)
    {
        await using var context = _db.CreateContext();
        var evidence = await new DbProposalUseEvidenceProvider(context, new StockClock(Now), new ProposalUseScope { EvaluatedOrderId = evaluated }).GetUseAsync(recommendation, CancellationToken.None);
        Assert.Equal((recommendation, Now), (evidence!.ProposalId, evidence.Metadata!.ObservedAt));
        return evidence.OtherOrderNumbers!;
    }

    [Fact]
    public async Task Only_orders_of_that_very_recommendation_count_and_not_the_one_being_checked()
    {
        var first = await AddOrderAsync("PO-000001", "rec-1");
        await AddOrderAsync("PO-000002", "rec-2");
        await AddOrderAsync("PO-000003", null);

        Assert.Equal(["PO-000001"], await UseAsync("rec-1"));
        Assert.Empty(await UseAsync("rec-1", evaluated: first));
        Assert.Equal(["PO-000001"], await UseAsync("rec-1", evaluated: first + 1));
        Assert.Empty(await UseAsync("rec-3"));
    }

    [Theory]
    [InlineData(OrderStatus.Cancelled)]
    [InlineData(OrderStatus.Rejected)]
    [InlineData(OrderStatus.GovernanceDenied)]
    [InlineData(OrderStatus.Executed)]
    public async Task An_order_counts_whatever_became_of_it(OrderStatus status)
    {
        await AddOrderAsync("PO-000001", "rec-1", status);
        Assert.Equal(["PO-000001"], await UseAsync("rec-1"));
    }

    [Fact]
    public async Task The_database_itself_refuses_a_second_order_of_one_recommendation()
    {
        await AddOrderAsync("PO-000001", "rec-1", OrderStatus.Cancelled);

        var refused = await Assert.ThrowsAsync<DbUpdateException>(() => AddOrderAsync("PO-000002", "rec-1"));

        Assert.Contains("Orders.RecommendationId", refused.InnerException!.Message);
        await using var context = _db.CreateContext();
        Assert.Equal(1, await context.Orders.CountAsync());
    }
}
