using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.AuditLedgerWriter;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

public sealed class LedgerEventsTests
{
    [Fact]
    public async Task Auditor_reads_scoped_events_in_pages_without_changing_evidence()
    {
        using var world = await OrderWorld.StartAsync();
        var order = await world.SubmitAsync();
        var beforeLedger = File.ReadAllBytes(world.LedgerPath);
        var beforeRows = await world.DbAsync(db => db.AuditEvents.CountAsync());

        var (status, first) = await world.Auditor.GetAsync("/api/audit/ledger-events?take=2");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Verified", first.GetProperty("ledgerState").GetString());
        var firstEvents = first.GetProperty("events").EnumerateArray().ToList();
        Assert.Equal(2, firstEvents.Count);
        var before = first.GetProperty("nextBeforeSequence").GetInt32();
        var (nextStatus, second) = await world.Auditor.GetAsync($"/api/audit/ledger-events?take=2&before={before}");
        Assert.Equal(HttpStatusCode.OK, nextStatus);
        Assert.All(second.GetProperty("events").EnumerateArray(), item => Assert.True(item.GetProperty("sequence").GetInt32() < before));

        var orderNumber = order.GetProperty("summary").GetProperty("orderNumber").GetString();
        var (filteredStatus, filtered) = await world.Auditor.GetAsync($"/api/audit/ledger-events?orderNumber={orderNumber}&eventType=OrderSubmitted");
        Assert.Equal(HttpStatusCode.OK, filteredStatus);
        var only = Assert.Single(filtered.GetProperty("events").EnumerateArray());
        Assert.Equal(orderNumber, only.GetProperty("orderNumber").GetString());
        Assert.Equal("OrderSubmitted", only.GetProperty("eventType").GetString());
        Assert.Equal("Verified", only.GetProperty("evidenceState").GetString());

        var responseText = filtered.ToString();
        Assert.DoesNotContain("recordHash", responseText);
        Assert.DoesNotContain("snapshotHash", responseText);
        Assert.DoesNotContain("actorId", responseText);
        Assert.Equal(beforeRows, await world.DbAsync(db => db.AuditEvents.CountAsync()));
        Assert.Equal(beforeLedger, File.ReadAllBytes(world.LedgerPath));

        using var scopedAuditor = await world.App.SignedInAsync(Procurement.Identity.HumanRoles.Auditor, "limited-auditor@example.test", ("Manufacturing", "MNT-001", null));
        var (scopeStatus, outsideScope) = await scopedAuditor.GetAsync("/api/audit/ledger-events");
        Assert.Equal(HttpStatusCode.OK, scopeStatus);
        Assert.Empty(outsideScope.GetProperty("events").EnumerateArray());
    }

    [Fact]
    public async Task Missing_database_event_is_unconfirmed_and_changed_event_is_altered()
    {
        using var world = await OrderWorld.StartAsync();
        var order = await world.SubmitAsync();
        var orderNumber = order.GetProperty("summary").GetProperty("orderNumber").GetString()!;

        var highest = await world.DbAsync(db => db.AuditEvents.MaxAsync(e => (int?)e.LedgerSequence));
        var orphan = new Dictionary<string, object?>
        {
            ["eventId"] = Guid.NewGuid().ToString("D"),
            ["eventType"] = "TransitionNotApplied",
            ["orderVersion"] = 1L,
            ["occurredAt"] = DateTimeOffset.UtcNow.ToString("O"),
        };
        var ledger = world.App.Services.GetRequiredService<OrderEvidenceLedger>();
        await ledger.AppendAsync(orderNumber, [orphan], highest);
        var (_, unconfirmed) = await world.Auditor.GetAsync("/api/audit/ledger-events?eventType=TransitionNotApplied");
        Assert.Equal("Verified", unconfirmed.GetProperty("ledgerState").GetString());
        Assert.Equal("Unconfirmed", Assert.Single(unconfirmed.GetProperty("events").EnumerateArray()).GetProperty("evidenceState").GetString());

        var existingEventId = await world.DbAsync(db => db.AuditEvents.Where(e => e.EventType == "OrderCreated").Select(e => e.EventId).SingleAsync());
        world.Sql($"UPDATE AuditEvents SET Summary = 'changed outside the application' WHERE EventId = '{existingEventId}'");
        var (_, altered) = await world.Auditor.GetAsync("/api/audit/ledger-events?eventType=OrderCreated");
        Assert.Equal("Verified", altered.GetProperty("ledgerState").GetString());
        Assert.Equal("Altered", Assert.Single(altered.GetProperty("events").EnumerateArray()).GetProperty("evidenceState").GetString());
    }

    [Theory]
    [InlineData("changed")]
    [InlineData("missing")]
    public async Task Failed_or_unavailable_ledger_is_not_returned_as_verified(string failure)
    {
        using var world = await OrderWorld.StartAsync();
        await world.SubmitAsync();
        if (failure == "changed")
        {
            var text = File.ReadAllText(world.LedgerPath);
            File.WriteAllText(world.LedgerPath, text.Replace("\"OrderCreated\"", "\"OrderAltered\"", StringComparison.Ordinal));
        }
        else
        {
            File.Delete(world.LedgerPath);
        }

        var (status, response) = await world.Auditor.GetAsync("/api/audit/ledger-events");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(failure == "changed" ? "Altered" : "Unavailable", response.GetProperty("ledgerState").GetString());
        Assert.Empty(response.GetProperty("events").EnumerateArray());
        Assert.NotNull(response.GetProperty("verificationProblem").GetString());
    }

    [Theory]
    [InlineData("take=0")]
    [InlineData("before=-1")]
    public async Task Invalid_paging_parameters_are_rejected(string query)
    {
        using var world = await OrderWorld.StartAsync();

        Assert.Equal(HttpStatusCode.BadRequest, await world.Auditor.StatusAsync($"/api/audit/ledger-events?{query}"));
    }
}
