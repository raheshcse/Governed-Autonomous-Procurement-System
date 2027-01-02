using System.Net;
using System.Text.Json;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Orders;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Identity;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

/// <summary>The approved lifecycle from recommendation to simulated execution, with what each role sees and what is recorded.</summary>
public sealed class OrderLifecycleTests
{
    [Fact]
    public async Task A_recommendation_is_submitted_cleared_approved_executed_and_fully_evidenced()
    {
        using var w = await OrderWorld.StartAsync();

        // 1-2: a recommendation is not an order until the requester submits it.
        var recommendation = await w.RecommendAsync();
        Assert.Equal(0, await w.DbAsync(db => db.Orders.CountAsync()));
        var saved = (await w.Requester.GetAsync("/api/recommendations")).Json[0];
        Assert.Equal(recommendation, saved.GetProperty("id").GetString());

        // 3-4: governance evaluates and a cleared order enters the queue. It is not approved.
        var order = await w.SubmitAsync(recommendation);
        Assert.Equal("PendingApproval", Status(order));
        var recorded = (await w.ReadAsync(w.Auditor, order)).GetProperty("governance");
        Assert.True(recorded.GetProperty("cleared").GetBoolean());
        Assert.Equal(6, recorded.GetProperty("conditions").GetArrayLength());
        Assert.Equal(0, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
        Assert.Equal(0, await w.DbAsync(db => db.BudgetCommitments.CountAsync(c => c.OrderId != null)));

        // 5: the authorised approver sees it, with what is needed to decide.
        var queue = (await w.Approver.GetAsync("/api/orders?status=PendingApproval")).Json.GetProperty("orders");
        var row = Assert.Single(queue.EnumerateArray());
        Assert.Equal(["approve", "reject"], row.GetProperty("actions").EnumerateArray().Select(a => a.GetString()!));
        Assert.Equal("Allowed", row.GetProperty("governanceOutcome").GetString());
        Assert.Equal("requester@example.test", row.GetProperty("requesterName").GetString());
        var seen = await w.ReadAsync(w.Approver, order);
        Assert.True(seen.GetProperty("budget").GetProperty("remainingCents").GetInt64() > 0);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Approver.PostAsync($"/api/orders/{Id(order)}/review")).Status);
        Assert.Equal(HttpStatusCode.NoContent, (await w.Approver.PostAsync($"/api/orders/{Id(order)}/review")).Status);

        // 6-9: approval, bound to the snapshot and recorded.
        var approved = await w.DoAsync(w.Approver, seen, "approve", "Within the plan");
        Assert.Equal("Approved", Status(approved));
        var record = await w.DbAsync(db => db.ApprovalRecords.AsNoTracking().SingleAsync());
        Assert.Equal(order.GetProperty("summary").GetProperty("snapshotHash").GetString(), record.ContentHash);
        Assert.Equal((await w.App.UserAsync("approver@example.test")).Id, record.ApproverUserId);
        Assert.Equal(1_000_000, record.AuthorityLimitCents);
        Assert.NotNull(record.Signature);
        Assert.Contains(record.ContentHash, record.SignedPayload);
        var commitment = await w.DbAsync(db => db.BudgetCommitments.AsNoTracking().SingleAsync(c => c.OrderId != null));
        Assert.Equal(row.GetProperty("totalCents").GetInt64(), commitment.AmountCents);

        // 10: execution is the requester's own, separate, simulated step.
        var mine = await w.ReadAsync(w.Requester, order);
        var executed = await w.DoAsync(w.Requester, mine, "execute");
        Assert.Equal("Executed", Status(executed));
        Assert.StartsWith("SIM-PO-", executed.GetProperty("simulationReference").GetString());
        Assert.Contains("simulation", executed.GetProperty("notice").GetString(), StringComparison.OrdinalIgnoreCase);

        // 12-13: the auditor sees the whole history, checked, and can act on nothing.
        var evidence = await w.EvidenceAsync(order);
        Assert.Equal("Verified", evidence.GetProperty("overall").GetString());
        Assert.Empty(evidence.GetProperty("problems").EnumerateArray());
        Assert.True(evidence.GetProperty("ledger").GetProperty("sound").GetBoolean());
        var events = evidence.GetProperty("events").EnumerateArray().ToList();
        Assert.All(events, e => Assert.Equal("Verified", e.GetProperty("integrity").GetString()));
        Assert.All(events, e => Assert.False(string.IsNullOrEmpty(e.GetProperty("correlationId").GetString())));
        Assert.Equal(
            ["OrderCreated", "OrderSubmitted", "GovernanceEvaluationStarted", "GovernanceEvaluationCompleted", "EnteredApprovalQueue", "ApprovalReviewStarted",
             "GovernanceEvaluationStarted", "GovernanceEvaluationCompleted", "OrderApproved",
             "GovernanceRevalidationStarted", "GovernanceRevalidationCompleted", "ApprovalVerified", "ExecutionAuthorised", "ExecutionStarted", "ExecutionCompleted"],
            events.Select(e => e.GetProperty("eventType").GetString()!));
        Assert.Equal("Verified", Assert.Single(evidence.GetProperty("approvals").EnumerateArray()).GetProperty("signature").GetString());
        Assert.All(evidence.GetProperty("governanceDecisions").EnumerateArray(), d => Assert.Equal("Recorded", d.GetProperty("register").GetString()));
        Assert.Equal(3, evidence.GetProperty("governanceDecisions").EnumerateArray().Select(d => d.GetProperty("decisionId").GetString()).Distinct().Count());
        // The Gamma of each precondition is part of the evidence, also when the check passed.
        Assert.All(evidence.GetProperty("governanceDecisions").EnumerateArray(), d =>
        {
            var measured = d.GetProperty("conditions").EnumerateArray().Where(c => c.GetProperty("code").GetString()!.StartsWith("PRE-", StringComparison.Ordinal)).ToList();
            Assert.Equal(2, measured.Count);
            Assert.All(measured, c => Assert.True(c.GetProperty("gamma").GetDouble() > c.GetProperty("requiredGamma").GetDouble()));
        });
        Assert.Empty((await w.ReadAsync(w.Auditor, order)).GetProperty("summary").GetProperty("actions").EnumerateArray());

        // The report is built from the same evidence.
        var (status, report) = await w.Auditor.GetAsync("/api/audit/compliance-report");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(1, report.GetProperty("orderCount").GetInt32());
        Assert.Empty(report.GetProperty("policyExceptions").EnumerateArray());
        Assert.Equal("Verified", report.GetProperty("orders")[0].GetProperty("evidence").GetString());
        var csv = await w.Auditor.Http.GetStringAsync("/api/audit/compliance-report?format=csv");
        Assert.Contains("\"PO-000001\",\"Executed\"", csv);
        Assert.Equal(0, (await w.Auditor.GetAsync("/api/audit/compliance-report?from=2000-01-01&to=2000-12-31")).Json.GetProperty("orderCount").GetInt32());
        Assert.Equal(HttpStatusCode.Forbidden, await w.Requester.StatusAsync("/api/audit/compliance-report"));
        Assert.Equal(HttpStatusCode.Forbidden, await w.Approver.StatusAsync("/api/audit/compliance-report"));
    }

    [Fact]
    public async Task A_rejection_needs_a_reason_is_recorded_and_stops_the_order()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();

        Refused(await w.ActAsync(w.Approver, order, "reject"), HttpStatusCode.BadRequest, "REQUEST_INVALID");
        Refused(await w.ActAsync(w.Approver, order, "reject", "   "), HttpStatusCode.BadRequest, "REQUEST_INVALID");
        var rejected = await w.DoAsync(w.Approver, order, "reject", "Use existing stock first");
        Assert.Equal("Rejected", Status(rejected));

        var mine = await w.ReadAsync(w.Requester, order);
        Assert.Equal("Use existing stock first", mine.GetProperty("rejectionReason").GetString());
        Assert.Empty(mine.GetProperty("summary").GetProperty("actions").EnumerateArray());
        Refused(await w.ActAsync(w.Requester, mine, "execute"), HttpStatusCode.Conflict, "NOT_APPROVED");
        Refused(await w.ActAsync(w.Approver, rejected, "approve"), HttpStatusCode.Conflict, "ALREADY_DECIDED");
        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
        Assert.Equal("Verified", (await w.EvidenceAsync(order)).GetProperty("overall").GetString());
    }

    [Fact]
    public async Task Nothing_is_executed_without_an_approval()
    {
        var executor = new FailingExecutor();
        using var w = await OrderWorld.StartAsync(configure: app => app.ServiceChanges.Add(s => s.AddSingleton<ISimulatedExecutor>(executor)));
        var order = await w.SubmitAsync();

        Refused(await w.ActAsync(w.Requester, order, "execute"), HttpStatusCode.Conflict, "NOT_APPROVED");

        Assert.Equal(0, executor.Calls);
        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
        Assert.Equal("PendingApproval", Status(await w.ReadAsync(w.Requester, order)));
        var history = (await w.ReadAsync(w.Auditor, order)).GetProperty("history").EnumerateArray();
        Assert.Contains(history, h => h.GetProperty("eventType").GetString() == "OrderActionRefused" && h.GetProperty("reasonCode").GetString() == "NOT_APPROVED");
    }

    [Fact]
    public async Task A_failed_execution_is_recorded_and_can_be_tried_again()
    {
        var executor = new FailingExecutor { Failures = 1 };
        using var w = await OrderWorld.StartAsync(configure: app => app.ServiceChanges.Add(s => s.AddSingleton<ISimulatedExecutor>(executor)));
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");

        var failed = await w.DoAsync(w.Requester, approved, "execute");
        Assert.Equal("ExecutionFailed", Status(failed));
        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
        Assert.Contains("execute", failed.GetProperty("summary").GetProperty("actions").EnumerateArray().Select(a => a.GetString()));

        var done = await w.DoAsync(w.Requester, failed, "execute");
        Assert.Equal("Executed", Status(done));
        Refused(await w.ActAsync(w.Requester, done, "execute"), HttpStatusCode.Conflict, "ALREADY_EXECUTED");
        Assert.Equal(1, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
        Assert.Equal(2, executor.Calls);
        var types = (await w.EvidenceAsync(done)).GetProperty("events").EnumerateArray().Select(e => e.GetProperty("eventType").GetString()).ToList();
        Assert.Single(types, "ExecutionFailed");
        Assert.Single(types, "ExecutionCompleted");
    }

    [Fact]
    public async Task A_cancelled_order_frees_its_budget_and_cannot_go_on()
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");

        var cancelled = await w.DoAsync(w.Requester, approved, "cancel", "No longer needed");

        Assert.Equal("Cancelled", Status(cancelled));
        Assert.Equal(BudgetCommitmentStatus.Released, (await w.DbAsync(db => db.BudgetCommitments.AsNoTracking().SingleAsync(c => c.OrderId != null))).Status);
        Refused(await w.ActAsync(w.Requester, cancelled, "execute"), HttpStatusCode.Conflict, "NOT_APPROVED");
        Refused(await w.ActAsync(w.Requester, cancelled, "cancel"), HttpStatusCode.Conflict, "CANNOT_CANCEL");
    }

    [Fact]
    public async Task An_order_that_governance_denies_never_reaches_the_queue()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();
        await w.ChangeAsync(async db => (await db.BudgetAllocations.SingleAsync(a => a.CostCentreCode == CostCentre)).AllocatedCents = 3_000_100); // only NZ$1 is left

        var order = await w.SubmitAsync(recommendation);

        Assert.Equal("GovernanceDenied", Status(order));
        var recorded = (await w.ReadAsync(w.Auditor, order)).GetProperty("governance");
        Assert.False(recorded.GetProperty("cleared").GetBoolean());
        Assert.Contains(recorded.GetProperty("conditions").EnumerateArray(), c => c.GetProperty("code").GetString() == "PRE-01" && !c.GetProperty("passed").GetBoolean());
        Assert.Empty((await w.Approver.GetAsync("/api/orders?status=PendingApproval")).Json.GetProperty("orders").EnumerateArray());
        Refused(await w.ActAsync(w.Approver, order, "approve"), HttpStatusCode.Conflict, "NOT_PENDING_APPROVAL");
        Refused(await w.ActAsync(w.Requester, order, "execute"), HttpStatusCode.Conflict, "NOT_APPROVED");
        var report = (await w.Auditor.GetAsync("/api/audit/compliance-report")).Json;
        Assert.Contains(report.GetProperty("failedConditions").EnumerateArray(), c => c.GetProperty("name").GetString() == "PRE-01");
    }

    [Fact]
    public void An_order_can_only_move_along_the_approved_path()
    {
        foreach (var from in new[] { OrderStatus.Draft, OrderStatus.Submitted, OrderStatus.GovernancePending, OrderStatus.GovernanceDenied, OrderStatus.Rejected, OrderStatus.Cancelled })
        {
            Assert.False(OrderTransitions.IsAllowed(from, OrderStatus.Approved), from + " -> Approved");
            Assert.False(OrderTransitions.IsAllowed(from, OrderStatus.ExecutionPending), from + " -> ExecutionPending");
            Assert.False(OrderTransitions.IsAllowed(from, OrderStatus.Executed), from + " -> Executed");
        }

        Assert.False(OrderTransitions.IsAllowed(OrderStatus.GovernanceDenied, OrderStatus.PendingApproval));
        Assert.False(OrderTransitions.IsAllowed(OrderStatus.PendingApproval, OrderStatus.Executed));
        Assert.False(OrderTransitions.IsAllowed(OrderStatus.Approved, OrderStatus.Executed));
        Assert.All(Enum.GetValues<OrderStatus>(), to =>
        {
            Assert.False(OrderTransitions.IsAllowed(OrderStatus.Executed, to));
            Assert.False(OrderTransitions.IsAllowed(OrderStatus.Rejected, to));
            Assert.False(OrderTransitions.IsAllowed(OrderStatus.Cancelled, to));
        });
    }

    [Fact]
    public async Task Recorded_events_and_decisions_cannot_be_rewritten_through_the_application()
    {
        using var w = await OrderWorld.StartAsync();
        await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");

        await Assert.ThrowsAsync<InvalidOperationException>(() => w.ChangeAsync(async db => (await db.AuditEvents.FirstAsync()).Summary = "nothing happened"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.ChangeAsync(async db => db.AuditEvents.Remove(await db.AuditEvents.FirstAsync())));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.ChangeAsync(async db => (await db.ApprovalRecords.FirstAsync()).Comment = "changed"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => w.ChangeAsync(async db => db.ApprovalRecords.Remove(await db.ApprovalRecords.FirstAsync())));
    }
}

/// <summary>A simulated executor that fails as often as a test asks, and counts how often it was reached.</summary>
internal sealed class FailingExecutor : ISimulatedExecutor
{
    public int Failures { get; set; }

    public int Calls { get; private set; }

    public Task<SimulationResult> ExecuteAsync(Order order, CancellationToken cancellationToken)
    {
        Calls++;
        return Calls <= Failures
            ? Task.FromResult(new SimulationResult(false, null, "SIMULATED_FAILURE"))
            : new SimulatedExecutor().ExecuteAsync(order, cancellationToken);
    }
}
