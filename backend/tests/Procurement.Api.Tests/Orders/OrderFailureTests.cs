using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Operations;
using Procurement.Core.Domain.Entities;
using Procurement.Infrastructure.Persistence;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

/// <summary>Failures between the ledger and the database, and what monitoring is told about the order evidence.</summary>
public sealed class OrderFailureTests
{
    /// <summary>Makes the database refuse the event rows of an approval, which are saved after the ledger already has them.</summary>
    private sealed class RefuseApprovedEvent : SaveChangesInterceptor
    {
        public bool On { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            On && eventData.Context!.ChangeTracker.Entries<AuditEvent>().Any(e => e.State == EntityState.Added && e.Entity.EventType == "OrderApproved")
                ? throw new DbUpdateException("the disk is full")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    [Fact]
    public async Task An_approval_that_the_database_loses_after_the_ledger_has_it_is_not_an_approval_and_is_marked()
    {
        var refuse = new RefuseApprovedEvent();
        using var w = await OrderWorld.StartAsync(configure: app => app.ServiceChanges.Add(s =>
            s.ConfigureDbContext<ProcurementDbContext>(o => o.AddInterceptors(refuse))));
        var order = await w.SubmitAsync();
        refuse.On = true;

        var failed = await w.ActAsync(w.Approver, order, "approve");

        refuse.On = false;
        Assert.Equal(HttpStatusCode.Conflict, failed.Status);
        var after = await w.ReadAsync(w.Approver, order);
        Assert.Equal("PendingApproval", Status(after));
        Assert.Equal((0, 0), await w.DbAsync(async db => (await db.ApprovalRecords.CountAsync(), await db.BudgetCommitments.CountAsync(c => c.OrderId != null))));
        Refused(await w.ActAsync(w.Requester, after, "execute"), HttpStatusCode.Conflict, "NOT_APPROVED"); // the ledger entry alone approves nothing

        var evidence = await w.EvidenceAsync(order);
        Assert.True(evidence.GetProperty("ledger").GetProperty("sound").GetBoolean());
        Assert.Contains(evidence.GetProperty("ledgerOnlyEntries").EnumerateArray(), e => e.GetString()!.StartsWith("OrderApproved", StringComparison.Ordinal) && e.GetString()!.EndsWith("(marked as not applied)", StringComparison.Ordinal));
        var page = (await w.Auditor.GetAsync("/api/audit/ledger-events?evidence=Unconfirmed")).Json;
        Assert.Contains(page.GetProperty("events").EnumerateArray(), e => e.GetProperty("eventType").GetString() == "OrderApproved");

        Assert.Equal("Approved", Status(await w.DoAsync(w.Approver, after, "approve"))); // and the next try works
        Assert.Equal(1, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
    }

    private static async Task<string> HealthAsync(OrderWorld w)
    {
        using var monitoring = w.App.Open(); // no sign-in
        var (status, json) = await monitoring.GetAsync(OperationalHealth.ReadyPath);
        Assert.Equal(HttpStatusCode.OK, status);
        var check = json.GetProperty("checks").EnumerateArray().Single(c => c.GetProperty("name").GetString() == "order-evidence");
        return $"{check.GetProperty("status").GetString()} {check.GetProperty("code").GetString()}";
    }

    [Fact]
    public async Task Monitoring_sees_a_damaged_order_ledger_and_its_return()
    {
        using var w = await OrderWorld.StartAsync();
        Assert.Equal("Healthy OK", await HealthAsync(w)); // nothing recorded yet
        await w.SubmitAsync();
        w.App.Clock.Ahead += OrderEvidenceHealth.KeepFor;
        Assert.Equal("Healthy OK", await HealthAsync(w));

        var lines = File.ReadAllLines(w.LedgerPath);
        File.WriteAllText(w.LedgerPath, string.Join('\n', lines[..^1]) + "\n");
        Assert.Equal("Healthy OK", await HealthAsync(w)); // the last result is kept for half a minute, so that asking often costs nothing
        w.App.Clock.Ahead += OrderEvidenceHealth.KeepFor;
        Assert.Equal("Degraded ORDER_LEDGER_TRUNCATED", await HealthAsync(w));

        File.Delete(w.CheckpointPath);
        w.App.Clock.Ahead += OrderEvidenceHealth.KeepFor;
        Assert.Equal("Degraded ORDER_CHECKPOINT_MISSING", await HealthAsync(w));
    }
}
