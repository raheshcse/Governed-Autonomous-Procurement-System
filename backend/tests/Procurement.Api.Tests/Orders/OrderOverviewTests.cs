using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Procurement.Identity;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

/// <summary>The numbers of the start pages: real, complete, and only about what the person may see.</summary>
public sealed class OrderOverviewTests
{
    private static async Task<JsonElement> OverviewAsync(Identity.Browser who)
    {
        var (status, json) = await who.GetAsync("/api/orders/overview");
        Assert.True(status == HttpStatusCode.OK, $"{(int)status} {json}");
        return json;
    }

    private static int Count(JsonElement overview, string status) =>
        overview.GetProperty("byStatus").EnumerateArray().SingleOrDefault(s => s.GetProperty("status").GetString() == status) is { ValueKind: JsonValueKind.Object } found ? found.GetProperty("count").GetInt32() : 0;

    private static string[] Numbers(JsonElement overview, string list) => overview.GetProperty(list).EnumerateArray().Select(o => o.GetProperty("orderNumber").GetString()!).ToArray();

    [Fact]
    public async Task Each_role_is_told_what_waits_for_it_and_nothing_that_it_cannot_do()
    {
        using var w = await OrderWorld.StartAsync();
        var waiting = await w.SubmitAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");
        var total = waiting.GetProperty("summary").GetProperty("totalCents").GetInt64();

        var requester = await OverviewAsync(w.Requester);
        var approver = await OverviewAsync(w.Approver);
        var auditor = await OverviewAsync(w.Auditor);

        Assert.Equal((2, 1, 1), (requester.GetProperty("total").GetInt32(), Count(requester, "PendingApproval"), Count(requester, "Approved")));
        Assert.Equal([approved.GetProperty("summary").GetProperty("orderNumber").GetString()!], Numbers(requester, "needsYouOrders")); // it can be executed; the other one can only be cancelled
        Assert.Equal([waiting.GetProperty("summary").GetProperty("orderNumber").GetString()!], Numbers(approver, "needsYouOrders"));
        Assert.Equal((1, total), (approver.GetProperty("needsYou").GetInt32(), approver.GetProperty("needsYouCents").GetInt64()));
        Assert.Equal(JsonValueKind.String, approver.GetProperty("oldestWaitingSinceUtc").ValueKind);
        Assert.Equal((2, 0), (auditor.GetProperty("total").GetInt32(), auditor.GetProperty("needsYou").GetInt32()));
        Assert.False(auditor.GetProperty("truncated").GetBoolean());
    }

    [Fact]
    public async Task Orders_outside_the_scope_are_not_even_counted()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        using var otherRequester = await w.App.SignedInAsync(HumanRoles.Requester, "other@example.test", ("Manufacturing", CostCentre, null));
        using var otherApprover = await w.App.SignedInAsync(HumanRoles.Approver, "elsewhere@example.test", ("Maintenance", AccessGrant.Any, 1_000_000));
        using var smallApprover = await w.App.SignedInAsync(HumanRoles.Approver, "small@example.test", ("Manufacturing", AccessGrant.Any, 1));

        foreach (var who in new[] { otherRequester, otherApprover, smallApprover })
        {
            var overview = await OverviewAsync(who);
            Assert.Equal((0, 0, 0), (overview.GetProperty("total").GetInt32(), overview.GetProperty("needsYou").GetInt32(), overview.GetProperty("recent").GetArrayLength()));
        }
    }

    [Fact]
    public async Task An_Administrator_gets_the_progress_without_what_is_bought_or_from_whom()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        using var administrator = await w.App.SignedInAsync(HumanRoles.Administrator);

        var overview = await OverviewAsync(administrator);

        var row = overview.GetProperty("recent")[0];
        Assert.Equal(("", "", "", 0), (row.GetProperty("supplierName").GetString(), row.GetProperty("productName").GetString(), row.GetProperty("snapshotHash").GetString(), row.GetProperty("quantity").GetInt32()));
        Assert.Equal(0, overview.GetProperty("needsYou").GetInt32());
    }

    [Fact]
    public async Task Looking_at_the_overview_records_and_changes_nothing()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        var before = (await w.DbAsync(db => db.AuditEvents.CountAsync()), File.ReadAllText(w.LedgerPath), File.ReadAllText(w.CheckpointPath));

        await OverviewAsync(w.Approver);
        await w.Auditor.GetAsync("/api/governance");

        Assert.Equal(before, (await w.DbAsync(db => db.AuditEvents.CountAsync()), File.ReadAllText(w.LedgerPath), File.ReadAllText(w.CheckpointPath)));
    }
}
