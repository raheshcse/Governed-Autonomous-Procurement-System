using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Infrastructure.GovernanceAudit;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Tests.Orders;

public sealed class ConversationHistoryIsolationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Clearing_chat_history_or_deleting_the_one_chat_preserves_orders_governance_and_ledger_evidence(bool deleteOneChat)
    {
        using var world = await OrderWorld.StartAsync();
        var order = await world.SubmitAsync();
        var ledgerBefore = await File.ReadAllBytesAsync(world.LedgerPath);
        var before = await world.App.WithAsync(async services =>
        {
            var procurement = services.GetRequiredService<ProcurementDbContext>();
            var governance = services.GetRequiredService<GovernanceAuditDbContext>();
            return (
                await procurement.Recommendations.CountAsync(),
                await procurement.Orders.CountAsync(),
                await procurement.AuditEvents.CountAsync(),
                await procurement.ApprovalRecords.CountAsync(),
                await governance.GovernanceDecisionRecords.CountAsync());
        });

        var chat = Assert.Single((await world.Requester.GetAsync("/api/assistant/conversations")).Json.GetProperty("conversations").EnumerateArray().ToArray()).GetProperty("id").GetString();
        var clear = await world.Requester.SendAsync(HttpMethod.Delete, deleteOneChat ? $"/api/assistant/conversations/{chat}" : "/api/assistant/conversations");
        var after = await world.App.WithAsync(async services =>
        {
            var procurement = services.GetRequiredService<ProcurementDbContext>();
            var governance = services.GetRequiredService<GovernanceAuditDbContext>();
            return (
                await procurement.Recommendations.CountAsync(),
                await procurement.Orders.CountAsync(),
                await procurement.AuditEvents.CountAsync(),
                await procurement.ApprovalRecords.CountAsync(),
                await governance.GovernanceDecisionRecords.CountAsync(),
                await procurement.AssistantConversations.CountAsync(),
                await procurement.ChatMessages.CountAsync());
        });

        Assert.Equal(HttpStatusCode.NoContent, clear.Status);
        Assert.Equal(before, (after.Item1, after.Item2, after.Item3, after.Item4, after.Item5));
        Assert.Equal((0, 0), (after.Item6, after.Item7));
        Assert.Equal(ledgerBefore, await File.ReadAllBytesAsync(world.LedgerPath));
        Assert.Equal(System.Text.Json.JsonValueKind.Object, (await world.EvidenceAsync(order)).ValueKind);
    }
}
