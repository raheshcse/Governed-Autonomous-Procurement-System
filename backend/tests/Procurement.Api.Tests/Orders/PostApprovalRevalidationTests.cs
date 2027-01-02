using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Api.GovernanceAudit;
using Procurement.Api.Orders;
using Procurement.Api.Tests.Identity;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Execution;
using Procurement.Governance.Policies;
using Procurement.Governance.Specifications;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

/// <summary>
/// A human approval and a governance clearance are two controls, and neither replaces the other: whatever a person approved is checked again, completely, at the moment it would be
/// executed. Everything is real except for the language model and, where a test says so, what happens around the governance gate.
/// </summary>
public sealed class PostApprovalRevalidationTests
{
    private const string Ledger = "/api/audit/ledger-events";

    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    private static List<JsonElement> List(JsonElement parent, string name) => parent.GetProperty(name).EnumerateArray().ToList();

    private static Task<OrderWorld> StartAsync(FailingExecutor executor, Action<IdentityWorld>? configure = null) => OrderWorld.StartAsync(configure: app =>
    {
        app.ServiceChanges.Add(s => s.AddSingleton<ISimulatedExecutor>(executor));
        configure?.Invoke(app);
    });

    private static void Gate(IdentityWorld app, Func<IServiceProvider, IProposalGovernanceGate, IProposalGovernanceGate> around) =>
        app.ServiceChanges.Add(s => s.AddScoped(p => around(p, ActivatorUtilities.CreateInstance<ProposalGovernanceGate>(p))));

    private static async Task<JsonElement> ApprovedAsync(OrderWorld w) => await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve", "Within the plan");

    /// <summary>The ledger events of the order as the Auditor gets them, oldest first. Each one must verify.</summary>
    private static async Task<List<JsonElement>> EventsAsync(OrderWorld w, JsonElement order)
    {
        var (status, page) = await w.Auditor.GetAsync($"{Ledger}?take=100&sort=oldest&orderNumber={Text(order.GetProperty("summary"), "orderNumber")}");
        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Verified", Text(page, "ledgerState"));
        var events = List(page, "events").Where(e => e.GetProperty("requestId").ValueKind == JsonValueKind.Null).ToList();
        Assert.All(events, e => Assert.Equal("Verified", Text(e, "evidenceState")));
        return events;
    }

    private static async Task<List<string?>> AfterApprovalAsync(OrderWorld w, JsonElement order) =>
        (await EventsAsync(w, order)).Select(e => Text(e, "eventType")).SkipWhile(t => t != "OrderApproved").Skip(1).ToList();

    private static async Task<List<string?>> NumbersAsync(Browser who, string status) =>
        List((await who.GetAsync("/api/orders?status=" + status)).Json, "orders").Select(o => Text(o, "orderNumber")).ToList();

    private static Task ChangeAsync(OrderWorld w, JsonElement order, string cause) => w.ChangeAsync(async db =>
    {
        var id = Id(order);
        var product = await db.Products.Include(p => p.Supplier).FirstAsync(p => db.OrderLines.Any(l => l.OrderId == id && l.ProductId == p.Id));
        var budget = await db.BudgetAllocations.SingleAsync(a => a.CostCentreCode == CostCentre);
        switch (cause)
        {
            case "suspended": product.Supplier.ComplianceStatus = SupplierComplianceStatus.Suspended; break;
            case "pending": product.Supplier.ComplianceStatus = SupplierComplianceStatus.Pending; break;
            case "stock": product.StockQuantity = 155; break; // 150 are reserved, so 5 are left for an order of 10
            case "budget": budget.AllocatedCents = 3_000_100; break; // only NZ$1 is left
            case "budget-ended": budget.IsActive = false; break;
            case "price": product.UnitPriceCents += 100; break;
            case "inactive": product.IsActive = false; break;
            default: throw new ArgumentOutOfRangeException(nameof(cause));
        }
    });

    // ------------------------------------------------------------------ it fails

    [Theory]
    [InlineData("suspended", "INV-01")]
    [InlineData("pending", "INV-01")]
    [InlineData("stock", "PRE-02")]
    [InlineData("budget", "PRE-01")]
    [InlineData("budget-ended", "INV-04, PRE-01")]
    [InlineData("inactive", "CATALOGUE_CHANGED")]
    [InlineData("price", "CATALOGUE_CHANGED")]
    public async Task What_fails_after_the_approval_blocks_the_execution_and_leaves_the_approval_on_record(string cause, string reason)
    {
        var executor = new FailingExecutor();
        using var w = await StartAsync(executor);
        var approved = await ApprovedAsync(w);
        var before = await w.DbAsync(db => db.ApprovalRecords.AsNoTracking().SingleAsync());
        await ChangeAsync(w, approved, cause);

        var (status, _) = await w.ActAsync(w.Requester, approved, "execute");

        // Nothing is executed, and nobody can take the order further: not with the old approval and not with another one.
        Assert.Equal(HttpStatusCode.Conflict, status);
        Assert.Equal((0, 0), (executor.Calls, await w.DbAsync(db => db.SimulatedExecutions.CountAsync())));
        var order = await w.ReadAsync(w.Auditor, approved);
        Assert.Equal("GovernanceDenied", Status(order));
        Refused(await w.ActAsync(w.Requester, approved, "execute"), HttpStatusCode.Conflict, "NOT_APPROVED");
        Refused(await w.ActAsync(w.Approver, approved, "approve"), HttpStatusCode.Conflict, "NOT_PENDING_APPROVAL");
        Assert.Equal(0, executor.Calls);
        foreach (var person in new[] { w.Requester, w.Approver, w.Auditor })
        {
            Assert.Empty(List((await w.ReadAsync(person, approved)).GetProperty("summary"), "actions"));
        }

        // What the person decided is as it was, signature included. It only no longer counts, and its budget is free again.
        var after = await w.DbAsync(db => db.ApprovalRecords.AsNoTracking().SingleAsync());
        Assert.Equal((before.Signature, before.SignedPayload, before.ApproverUserId, before.DecidedAtUtc, ApprovalDecision.Approved, true),
            (after.Signature, after.SignedPayload, after.ApproverUserId, after.DecidedAtUtc, after.Decision, after.IsSuperseded));
        Assert.Equal(BudgetCommitmentStatus.Released, (await w.DbAsync(db => db.BudgetCommitments.AsNoTracking().SingleAsync(c => c.OrderId != null))).Status);
        var evidence = await w.EvidenceAsync(approved);
        Assert.Equal("Verified", Text(evidence, "overall"));
        Assert.Equal("Verified", Text(Assert.Single(List(evidence, "approvals")), "signature"));
        Assert.Contains(List(evidence, "completeness"), c => Text(c, "evidence") == "human approval record" && c.GetProperty("present").GetBoolean());

        // The ledger tells it in this order: approved by a person, check started, its result, denied by governance. Then the two refused attempts.
        Assert.Equal(["GovernanceRevalidationStarted", "GovernanceRevalidationCompleted", "GovernanceDenied", "OrderActionRefused", "OrderActionRefused"], await AfterApprovalAsync(w, approved));
        var events = await EventsAsync(w, approved);
        var denied = events.Single(e => Text(e, "eventType") == "GovernanceDenied");
        Assert.Equal(("Denied", reason, "System"), (Text(denied, "outcome"), Text(denied, "reasonCode"), Text(denied, "actor")));
        Assert.Equal(("Approved", "Approver"), (Text(events.Single(e => Text(e, "eventType") == "OrderApproved"), "outcome"), Text(events.Single(e => Text(e, "eventType") == "OrderApproved"), "actor")));
        var completed = events.Single(e => Text(e, "eventType") == "GovernanceRevalidationCompleted");
        if (cause != "price") // the six conditions do not compare the price with the catalogue; the backend does
        {
            Assert.Equal("Denied", Text(completed, "outcome"));
        }

        // Its detail names the condition and its finding, from the recorded decision.
        var governance = (await w.Auditor.GetAsync($"{Ledger}/{completed.GetProperty("sequence").GetInt32()}")).Json.GetProperty("governance");
        Assert.Equal(("Recorded", "execution"), (Text(governance, "register"), Text(governance, "stage")));
        if (reason != "CATALOGUE_CHANGED")
        {
            Assert.Equal(reason, Text(completed, "reasonCode"));
            Assert.Equal(reason.Split(", "), List(governance, "conditions").Where(c => !c.GetProperty("passed").GetBoolean()).Select(c => Text(c, "code")!).Order(StringComparer.Ordinal));
        }
    }

    [Theory]
    [InlineData("suspended")]
    [InlineData("price")]
    public async Task Everybody_who_may_see_the_order_is_told_that_it_was_approved_and_then_stopped(string cause)
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await ApprovedAsync(w);
        await ChangeAsync(w, approved, cause);
        await w.ActAsync(w.Requester, approved, "execute");

        var forApprover = await w.ReadAsync(w.Approver, approved);
        Assert.True(forApprover.GetProperty("denial").GetProperty("afterApproval").GetBoolean());
        Assert.Contains(cause == "price" ? "price" : "suspended", Text(forApprover.GetProperty("denial"), "message")!, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("Denied", Text(forApprover.GetProperty("summary"), "governanceOutcome")); // never "cleared" beside "denied"
        Assert.False(forApprover.GetProperty("governance").GetProperty("cleared").GetBoolean());
        Assert.Contains(List(forApprover, "checks"), c => !c.GetProperty("passed").GetBoolean());
        Assert.DoesNotContain("INV-", forApprover.ToString(), StringComparison.Ordinal);

        var forAuditor = await w.ReadAsync(w.Auditor, approved);
        Assert.Contains("Execution is blocked", Text(forAuditor.GetProperty("denial"), "message")!, StringComparison.Ordinal);

        var forRequester = await w.ReadAsync(w.Requester, approved);
        Assert.Equal(JsonValueKind.Null, forRequester.GetProperty("denial").ValueKind); // the requester reads the progress
        Assert.Contains("It was approved", Text(forRequester.GetProperty("progress"), "message")!, StringComparison.Ordinal);
        Assert.Single(List(forRequester, "decisions"), d => Text(d, "decision") == "Approved" && d.GetProperty("superseded").GetBoolean());
    }

    [Fact]
    public async Task A_stricter_policy_applies_to_an_order_that_was_approved_under_the_old_one()
    {
        var executor = new FailingExecutor();
        var stricter = false;
        using var w = await StartAsync(executor, app => Gate(app, (p, real) =>
        {
            if (!stricter) { return real; }
            var options = new GovernancePolicyOptions { StockGammaThreshold = 1_000_000 };
            var specification = ProcurementGovernanceSpecification.CreateActivatedAsync(options).GetAwaiter().GetResult();
            return new ProposalGovernanceGate(new ProcurementGovernanceService(specification, options, p.GetRequiredService<GovernanceEvidenceCollector>()), null, p.GetRequiredService<IGovernanceAuditRecorder>());
        }));
        var approved = await ApprovedAsync(w);
        stricter = true;

        Assert.Equal(HttpStatusCode.Conflict, (await w.ActAsync(w.Requester, approved, "execute")).Status);

        Assert.Equal((0, "GovernanceDenied"), (executor.Calls, Status(await w.ReadAsync(w.Auditor, approved))));
        Assert.Equal("PRE-02", Text((await EventsAsync(w, approved)).Single(e => Text(e, "eventType") == "GovernanceDenied"), "reasonCode"));
    }

    // ------------------------------------------------------------------ it passes

    [Fact]
    public async Task What_still_passes_is_authorised_and_only_then_executed()
    {
        var executor = new FailingExecutor();
        using var w = await StartAsync(executor);
        var approved = await ApprovedAsync(w);
        Assert.Equal(0, executor.Calls); // an approval executes nothing by itself

        var done = await w.DoAsync(w.Requester, approved, "execute");

        Assert.Equal(("Executed", 1), (Status(done), executor.Calls));
        Assert.Equal(["GovernanceRevalidationStarted", "GovernanceRevalidationCompleted", "ApprovalVerified", "ExecutionAuthorised", "ExecutionStarted", "ExecutionCompleted"], await AfterApprovalAsync(w, approved));
        var events = await EventsAsync(w, approved);
        Assert.Equal("Allowed", Text(events.Single(e => Text(e, "eventType") == "GovernanceRevalidationCompleted"), "outcome"));
        var authorised = events.Single(e => Text(e, "eventType") == "ExecutionAuthorised");
        Assert.Equal(("Authorised", "Requester"), (Text(authorised, "outcome"), Text(authorised, "actor")));
        Assert.Equal(Text(events.Single(e => Text(e, "eventType") == "GovernanceRevalidationCompleted"), "governanceDecisionId"), Text(authorised, "governanceDecisionId")); // authorised by this check, not by an earlier one
        Assert.Contains(List(await w.EvidenceAsync(approved), "completeness"), c => Text(c, "evidence") == "governance clearance after the approval" && c.GetProperty("present").GetBoolean());
        var centre = (await w.Auditor.GetAsync("/api/governance")).Json;
        Assert.Contains(List(centre, "recentChecks"), c => Text(c, "stage") == "execution" && Text(c, "outcome") == "Allowed");
    }

    // ------------------------------------------------------------------ nothing can change in between, and no clearance lasts

    [Fact]
    public async Task Nothing_can_change_between_the_check_and_the_authorisation_that_rests_on_it()
    {
        OrderWorld? world = null;
        var attempts = new List<string>();
        var on = false;
        using var w = world = await OrderWorld.StartAsync(configure: app => Gate(app, (_, real) => new RecommendationEvidenceTests.Watched(real, after: () =>
        {
            if (!on) { return; }
            try
            {
                using var other = new SqliteConnection($"Data Source={Path.Combine(world!.App.Folder, "procurement.db")};Pooling=False;Default Timeout=1");
                other.Open();
                using var command = other.CreateCommand();
                command.CommandText = "UPDATE Suppliers SET ComplianceStatus = 'Suspended'";
                attempts.Add("changed " + command.ExecuteNonQuery());
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode == 5)
            {
                attempts.Add("had to wait");
            }
        })));
        var approved = await ApprovedAsync(w);
        var second = await ApprovedAsync(w);
        on = true;

        Assert.Equal("Executed", Status(await w.DoAsync(w.Requester, approved, "execute")));

        Assert.Equal(["had to wait"], attempts); // the supplier was approved until the authorisation was saved
        on = false;
        w.Sql("UPDATE Suppliers SET ComplianceStatus = 'Suspended'"); // now the change goes through, and the next order meets it
        Assert.Equal(HttpStatusCode.Conflict, (await w.ActAsync(w.Requester, second, "execute")).Status);
        Assert.Equal("GovernanceDenied", Status(await w.ReadAsync(w.Auditor, second)));
    }

    [Theory]
    [InlineData("ExecutionFailed")]
    [InlineData("ExecutionPending")]
    [InlineData("Executing")]
    public async Task An_earlier_authorisation_does_not_last_until_the_next_attempt(string left)
    {
        var executor = new FailingExecutor { Failures = 1 };
        using var w = await StartAsync(executor);
        var approved = await ApprovedAsync(w);
        var failed = await w.DoAsync(w.Requester, approved, "execute");
        Assert.Equal("ExecutionFailed", Status(failed));
        if (left != "ExecutionFailed")
        {
            w.Sql($"UPDATE Orders SET Status = '{left}'"); // as after a server that stopped in the middle
        }

        await ChangeAsync(w, approved, "suspended");

        Assert.Equal(HttpStatusCode.Conflict, (await w.ActAsync(w.Requester, failed, "execute")).Status);
        Assert.Equal((1, "GovernanceDenied"), (executor.Calls, Status(await w.ReadAsync(w.Auditor, approved))));
    }

    [Fact]
    public async Task Attempts_at_the_same_moment_give_one_denial()
    {
        var executor = new FailingExecutor();
        using var w = await StartAsync(executor);
        var approved = await ApprovedAsync(w);
        await ChangeAsync(w, approved, "suspended");

        var answers = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => w.ActAsync(w.Requester, approved, "execute")));

        Assert.All(answers, a => Assert.Equal(HttpStatusCode.Conflict, a.Status));
        Assert.Equal(0, executor.Calls);
        var types = await AfterApprovalAsync(w, approved);
        Assert.Single(types, "GovernanceRevalidationStarted");
        Assert.Single(types, "GovernanceRevalidationCompleted");
        Assert.Single(types, "GovernanceDenied");
    }

    // ------------------------------------------------------------------ no result, or no evidence

    [Theory]
    [InlineData("execute")]
    [InlineData("approve")]
    public async Task An_interrupted_check_is_recorded_authorises_nothing_and_can_be_repeated(string action)
    {
        var executor = new FailingExecutor();
        var on = false;
        using var w = await StartAsync(executor, app => Gate(app, (p, real) => on ? new RecommendationEvidenceTests.Leaving(p.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()) : real));
        var execute = action == "execute";
        var order = execute ? await ApprovedAsync(w) : await w.SubmitAsync();
        var who = execute ? w.Requester : w.Approver;
        var events = await w.DbAsync(db => db.AuditEvents.CountAsync());
        on = true;

        try
        {
            await w.ActAsync(who, order, action);
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            // The connection was closed on purpose.
        }

        for (var i = 0; i < 100 && await w.DbAsync(db => db.AuditEvents.CountAsync()) < events + 2; i++)
        {
            await Task.Delay(50); // the server finishes the record after the connection has gone
        }

        on = false;
        var last = (await EventsAsync(w, order)).TakeLast(2).ToList();
        Assert.Equal(execute ? ["GovernanceRevalidationStarted", "GovernanceRevalidationCompleted"] : ["GovernanceEvaluationStarted", "GovernanceEvaluationCompleted"], last.Select(e => Text(e, "eventType")));
        Assert.Equal(("Unavailable", "EVALUATION_INTERRUPTED"), (Text(last[1], "outcome"), Text(last[1], "reasonCode")));
        Assert.Equal((0, execute ? "Approved" : "PendingApproval"), (executor.Calls, Status(await w.ReadAsync(w.Auditor, order))));
        Assert.Equal(execute ? "Executed" : "Approved", Status(await w.DoAsync(who, order, action)));
        Assert.Equal("Verified", Text(await w.EvidenceAsync(order), "overall"));
    }

    [Fact]
    public async Task A_check_without_a_result_is_neither_a_clearance_nor_a_denial()
    {
        var executor = new FailingExecutor();
        var broken = false;
        using var w = await StartAsync(executor, app => Gate(app, (_, real) => broken ? new Silent() : real));
        var approved = await ApprovedAsync(w);
        broken = true;

        Refused(await w.ActAsync(w.Requester, approved, "execute"), HttpStatusCode.ServiceUnavailable, "CHECKS_UNAVAILABLE");

        Assert.Equal((0, "Approved"), (executor.Calls, Status(await w.ReadAsync(w.Auditor, approved))));
        Assert.Equal(["GovernanceRevalidationStarted", "GovernanceRevalidationCompleted", "OrderActionRefused"], await AfterApprovalAsync(w, approved));
        var completed = (await EventsAsync(w, approved)).Single(e => Text(e, "eventType") == "GovernanceRevalidationCompleted");
        Assert.Equal(("Unavailable", "GOVERNANCE_UNAVAILABLE"), (Text(completed, "outcome"), Text(completed, "reasonCode")));
        broken = false;
        Assert.Equal("Executed", Status(await w.DoAsync(w.Requester, approved, "execute")));
    }

    /// <summary>A gate that never has a result, as after an error inside governance.</summary>
    private sealed class Silent : IProposalGovernanceGate
    {
        public Task<ProposalGovernanceSummary> EvaluateAsync(ProcurementRunState run, CancellationToken cancellationToken) => Task.FromResult(ProposalGovernanceGate.NotEvaluated("Error"));
    }

    [Theory]
    [InlineData("GovernanceRevalidationStarted")]
    [InlineData("ExecutionAuthorised")]
    public async Task Without_its_evidence_nothing_is_authorised(string lost)
    {
        var executor = new FailingExecutor();
        var refuse = new RecommendationEvidenceTests.RefuseRow();
        using var w = await StartAsync(executor, app => app.ServiceChanges.Add(s => s.ConfigureDbContext<ProcurementDbContext>(o => o.AddInterceptors(refuse))));
        var approved = await ApprovedAsync(w);
        refuse.Type = lost;

        var (status, _) = await w.ActAsync(w.Requester, approved, "execute");

        refuse.Type = null;
        Assert.NotEqual(HttpStatusCode.OK, status);
        Assert.Equal((0, "Approved"), (executor.Calls, Status(await w.ReadAsync(w.Auditor, approved))));
        Assert.Equal(0, await w.DbAsync(db => db.AuditEvents.CountAsync(e => e.EventType == "ExecutionAuthorised")));
        Assert.Equal("Executed", Status(await w.DoAsync(w.Requester, approved, "execute")));
        Assert.Equal(1, executor.Calls);
    }

    // ------------------------------------------------------------------ what each status means

    [Fact]
    public async Task The_governance_filter_holds_orders_that_governance_stopped_and_nothing_else()
    {
        var executor = new FailingExecutor();
        using var w = await StartAsync(executor);

        // Rejected by a person: a human decision, although governance had no objection.
        var rejected = await w.DoAsync(w.Approver, await w.SubmitAsync(), "reject", "Use the stock we have");
        // Executed, but the execution failed: a technical failure.
        executor.Failures = 1;
        var failed = await w.DoAsync(w.Requester, await ApprovedAsync(w), "execute");
        var cancelled = await w.DoAsync(w.Requester, await ApprovedAsync(w), "cancel", "Not needed");
        var afterApproval = await ApprovedAsync(w);
        var atApproval = await w.SubmitAsync();
        var recommendation = await w.RecommendAsync();
        await ChangeAsync(w, afterApproval, "suspended");
        var atSubmission = await w.SubmitAsync(recommendation);
        await w.ActAsync(w.Approver, atApproval, "approve");
        await w.ActAsync(w.Requester, afterApproval, "execute");
        // Blocked before there was an order.
        var orders = await w.DbAsync(db => db.Orders.CountAsync());
        var (_, run) = await w.Requester.PostAsync("/api/procurement/runs", new { message = "I need 10 reams of A4 copy paper", industryCode = "general", costCentreCode = CostCentre });
        Assert.Equal("NoEligibleCandidates", Text(run, "status"));

        string?[] stopped = [.. new[] { atSubmission, atApproval, afterApproval }.Select(o => Text(o.GetProperty("summary"), "orderNumber")).OrderDescending(StringComparer.Ordinal)];
        foreach (var person in new[] { w.Approver, w.Auditor, w.Requester })
        {
            Assert.Equal(stopped, await NumbersAsync(person, "GovernanceDenied"));
            Assert.Equal([Text(rejected.GetProperty("summary"), "orderNumber")], await NumbersAsync(person, "Rejected"));
            Assert.Equal([Text(failed.GetProperty("summary"), "orderNumber")], await NumbersAsync(person, "ExecutionFailed"));
            Assert.Equal([Text(cancelled.GetProperty("summary"), "orderNumber")], await NumbersAsync(person, "Cancelled"));
        }

        Assert.Equal(orders, await w.DbAsync(db => db.Orders.CountAsync())); // the blocked recommendation is no order
        foreach (var (order, wasApproved) in new[] { (atSubmission, false), (atApproval, false), (afterApproval, true) })
        {
            Assert.Equal(wasApproved, (await w.ReadAsync(w.Approver, order)).GetProperty("denial").GetProperty("afterApproval").GetBoolean());
        }

        Assert.Equal(JsonValueKind.Null, (await w.ReadAsync(w.Approver, rejected)).GetProperty("denial").ValueKind);

        // Each has its own event, and the ledger of the rejected order says nothing about a denial.
        Assert.Contains("OrderRejected", (await EventsAsync(w, rejected)).Select(e => Text(e, "eventType")));
        Assert.DoesNotContain("GovernanceDenied", (await EventsAsync(w, rejected)).Select(e => Text(e, "eventType")));
        var blocked = Assert.Single(List((await w.Auditor.GetAsync(Ledger + "?eventType=RecommendationBlocked")).Json, "events"));
        Assert.Equal(JsonValueKind.Null, blocked.GetProperty("orderId").ValueKind);
    }

    [Fact]
    public async Task An_approver_sees_stopped_orders_only_within_the_own_authority()
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await ApprovedAsync(w);
        await ChangeAsync(w, approved, "suspended");
        await w.ActAsync(w.Requester, approved, "execute");
        using var elsewhere = await w.App.SignedInAsync(HumanRoles.Approver, "elsewhere@example.test", ("Maintenance", AccessGrant.Any, 1_000_000));
        using var administrator = await w.App.SignedInAsync(HumanRoles.Administrator, "administrator@example.test");

        Assert.Empty(await NumbersAsync(elsewhere, "GovernanceDenied"));
        Assert.Equal(HttpStatusCode.NotFound, await elsewhere.StatusAsync($"/api/orders/{Id(approved)}"));
        foreach (var person in new[] { w.Requester, w.Approver, elsewhere, administrator })
        {
            Assert.Equal(HttpStatusCode.Forbidden, await person.StatusAsync(Ledger));
            Assert.Equal(HttpStatusCode.Forbidden, await person.StatusAsync($"/api/orders/{Id(approved)}/evidence"));
        }

        Assert.Equal(JsonValueKind.Null, (await w.ReadAsync(administrator, approved)).GetProperty("denial").ValueKind);
    }
}
