using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Api.Orders;
using Procurement.Api.Tests.Identity;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

/// <summary>
/// What governance decided about a request for a recommendation is in the evidence ledger and can be found by the Auditor, also when no order ever comes of it.
/// Everything is real except for the language model.
/// </summary>
public sealed class RecommendationEvidenceTests
{
    private const string Ledger = "/api/audit/ledger-events";
    private const string MopRequest = "Recommend 2 microfibre mop heads for our cleaning team.";

    private static async Task<JsonElement> ReadAsync(OrderWorld w, string query = "", Browser? who = null)
    {
        var (status, json) = await (who ?? w.Auditor).GetAsync(Ledger + query);
        Assert.True(status == HttpStatusCode.OK, $"{(int)status} {json}");
        return json;
    }

    private static List<JsonElement> Events(JsonElement page) => page.GetProperty("events").EnumerateArray().ToList();

    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    private static async Task<List<string?>> TypesAsync(OrderWorld w) => Events(await ReadAsync(w, "?take=100&sort=oldest")).Select(e => Text(e, "eventType")).ToList();

    private static async Task<JsonElement> DetailAsync(OrderWorld w, string eventType)
    {
        var only = Assert.Single(Events(await ReadAsync(w, "?eventType=" + eventType)));
        return await ReadAsync(w, "/" + only.GetProperty("sequence").GetInt32());
    }

    /// <summary>Asks for something and takes the first product that is allowed to be recommended.</summary>
    private static Task<(HttpStatusCode Status, JsonElement Json)> AskAsync(OrderWorld w, string item, int quantity, string message, string? costCentre = CostCentre, string? messageId = null, string? conversation = null, long? limitCents = null)
    {
        w.App.Model.Normalize = _ => new NormalizedRequestDraft { ItemDescription = item, Quantity = quantity, BudgetAmount = limitCents / 100m, Currency = limitCents is null ? null : "NZD" };
        w.App.Model.Select = input => new SelectionDraft { SelectedProductIds = input.Candidates.Select(c => c.Id).Take(1).ToList(), Rationale = "It fits." };
        return w.Requester.PostAsync("/api/procurement/runs", new { message, industryCode = "general", costCentreCode = costCentre, clientMessageId = messageId, conversationId = conversation });
    }

    private static Task<(HttpStatusCode Status, JsonElement Json)> AskForMopHeadsAsync(OrderWorld w) => AskAsync(w, "microfibre mop heads", 2, MopRequest);

    private static long Registered(OrderWorld w)
    {
        using var connection = new SqliteConnection($"Data Source={Directory.GetFiles(w.App.Folder, "*audit*.db").Single()};Pooling=False;Mode=ReadOnly");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM GovernanceDecisionRecords";
        return (long)command.ExecuteScalar()!;
    }

    private static readonly string[] Trail = ["RecommendationRequested", "GovernanceEvaluationStarted", "GovernanceEvaluationCompleted"];

    // ------------------------------------------------------------------ the reported case

    [Fact]
    public async Task A_suspended_supplier_leaves_a_verified_INV_01_refusal_although_there_is_no_order()
    {
        using var w = await OrderWorld.StartAsync();

        var (status, run) = await AskForMopHeadsAsync(w);

        Assert.Equal((HttpStatusCode.OK, "NoEligibleCandidates"), (status, Text(run, "status")));
        Assert.False(run.GetProperty("purchaseOrderCreated").GetBoolean());
        Assert.Equal(JsonValueKind.Null, run.GetProperty("recommendationId").ValueKind);
        Assert.Equal((0, 0), await w.DbAsync(async db => (await db.Orders.CountAsync(), await db.Recommendations.CountAsync())));

        Assert.Equal([.. Trail, "RecommendationBlocked"], await TypesAsync(w));
        var page = await ReadAsync(w, "?eventType=RecommendationBlocked");
        Assert.Equal("Verified", Text(page, "ledgerState"));
        Assert.Contains("RecommendationBlocked", page.GetProperty("summary").GetProperty("eventTypes").EnumerateArray().Select(t => t.GetString())); // this is what the filter offers
        Assert.Equal(0, page.GetProperty("summary").GetProperty("relatedOrders").GetInt32());
        var blocked = Assert.Single(Events(page));
        Assert.Equal(("Blocked", "INV-01", "Verified", "System"), (Text(blocked, "outcome"), Text(blocked, "reasonCode"), Text(blocked, "evidenceState"), Text(blocked, "actor")));
        Assert.Equal("REQ-" + Text(run, "runId"), Text(blocked, "requestId"));
        Assert.Equal((JsonValueKind.Null, JsonValueKind.Null), (blocked.GetProperty("orderNumber").ValueKind, blocked.GetProperty("orderId").ValueKind));

        var detail = await DetailAsync(w, "GovernanceEvaluationCompleted");
        Assert.Equal(("Denied", "INV-01"), (Text(detail.GetProperty("recorded"), "outcome"), Text(detail.GetProperty("recorded"), "reasonCode")));
        var governance = detail.GetProperty("governance");
        Assert.Equal(("Recorded", "Denied", "recommendation", "1.1.0"), (Text(governance, "register"), Text(governance, "outcome"), Text(governance, "stage"), Text(governance, "specificationVersion")));
        Assert.True(governance.GetProperty("outcomeMatchesRegister").GetBoolean());
        var failed = Assert.Single(governance.GetProperty("conditions").EnumerateArray(), c => !c.GetProperty("passed").GetBoolean());
        Assert.Equal("INV-01", Text(failed, "code"));
        Assert.Contains("Suspended", failed.GetProperty("findings").ToString(), StringComparison.Ordinal);

        var about = detail.GetProperty("information").GetProperty("subject");
        Assert.Equal(("CLN-MOPHEAD", "Northland Cleaning Co", "Suspended", 2, CostCentre, "Manufacturing"),
            (Text(about, "sku"), Text(about, "supplierName"), Text(about, "supplierStatus"), about.GetProperty("quantity").GetInt32(), Text(about, "costCentreCode"), Text(about, "department")));
        Assert.False(string.IsNullOrEmpty(Text(detail.GetProperty("information"), "correlationId")));
        Assert.True(detail.GetProperty("integrity").GetProperty("coveredByCheckpoint").GetBoolean());

        var asked = await DetailAsync(w, "RecommendationRequested");
        Assert.Equal(("requester@example.test", "Requester", "HumanAction"),
            (Text(asked.GetProperty("information"), "actor"), Text(asked.GetProperty("information"), "actorRole"), Text(asked.GetProperty("information"), "category")));
        Assert.Equal(1, Registered(w));
    }

    [Fact]
    public async Task The_words_of_the_request_are_in_neither_the_ledger_nor_the_events()
    {
        using var w = await OrderWorld.StartAsync();

        await AskForMopHeadsAsync(w);

        Assert.DoesNotContain("cleaning team", File.ReadAllText(w.LedgerPath), StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Northland", File.ReadAllText(w.LedgerPath), StringComparison.OrdinalIgnoreCase); // ids and codes only
        Assert.All(await w.DbAsync(db => db.AuditEvents.AsNoTracking().ToListAsync()), e => Assert.DoesNotContain("cleaning team", e.Summary + e.DetailsJson, StringComparison.OrdinalIgnoreCase));
    }

    // ------------------------------------------------------------------ every result

    [Fact]
    public async Task A_cleared_recommendation_is_recorded_and_saved_together_with_its_evidence()
    {
        using var w = await OrderWorld.StartAsync();

        var id = await w.RecommendAsync();

        Assert.Equal([.. Trail, "RecommendationCleared"], await TypesAsync(w));
        var cleared = Assert.Single(Events(await ReadAsync(w, "?eventType=RecommendationCleared")));
        Assert.Equal(("Allowed", "REQ-" + id, "Verified"), (Text(cleared, "outcome"), Text(cleared, "requestId"), Text(cleared, "evidenceState")));
        Assert.Equal(JsonValueKind.Null, cleared.GetProperty("reasonCode").ValueKind);
        var row = await w.DbAsync(db => db.AuditEvents.AsNoTracking().SingleAsync(e => e.EventType == "RecommendationCleared"));
        Assert.Equal(await w.DbAsync(db => db.Recommendations.Select(r => r.ProposalHash).SingleAsync()), row.SnapshotHash);
        Assert.Contains("Nobody has approved it", row.Summary, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("stock", "PRE-02")] // refused by the backend: nothing is recommended
    [InlineData("budget", "PRE-01")] // recommended, but the cost centre cannot pay
    [InlineData("pending", "INV-01")]
    [InlineData("inactive", "PRODUCT_INACTIVE")]
    [InlineData("limit", "SPENDING_LIMIT_EXCEEDED")] // the person's own limit: a rule of the backend that governance does not have
    public async Task Every_kind_of_refusal_names_its_rule(string cause, string reason)
    {
        using var w = await OrderWorld.StartAsync();
        await w.ChangeAsync(async db =>
        {
            foreach (var paper in await db.Products.Include(p => p.Supplier).Where(p => p.Name.Contains("copy paper")).ToListAsync())
            {
                if (cause == "stock") { paper.StockQuantity = 3; }
                if (cause == "pending") { paper.Supplier.ComplianceStatus = SupplierComplianceStatus.Pending; }
                if (cause == "inactive") { paper.IsActive = false; }
            }

            if (cause == "budget")
            {
                foreach (var budget in await db.BudgetAllocations.Where(b => b.CostCentreCode == CostCentre).ToListAsync()) { budget.AllocatedCents = 100; }
            }
        });

        var (status, run) = await AskAsync(w, "A4 copy paper", 10, "I need 10 reams of A4 copy paper" + (cause == "limit" ? " for at most NZD 1" : string.Empty), limitCents: cause == "limit" ? 100 : null);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(run.GetProperty("outcome").GetProperty("canSubmit").GetBoolean());
        var blocked = Assert.Single(Events(await ReadAsync(w, "?eventType=RecommendationBlocked")));
        Assert.Contains(reason, Text(blocked, "reasonCode")!.Split(", "));
        Assert.Equal(("Blocked", "Verified"), (Text(blocked, "outcome"), Text(blocked, "evidenceState")));
        var completed = Events(await ReadAsync(w, "?eventType=GovernanceEvaluationCompleted"));
        Assert.NotEmpty(completed);
        if (cause == "limit")
        {
            Assert.Contains(completed, e => Text(e, "outcome") == "Allowed"); // governance's own answer is not made to fit the backend's
        }
        else
        {
            Assert.All(completed, e => Assert.Equal("Denied", Text(e, "outcome")));
        }

        Assert.Equal(0, await w.DbAsync(db => db.Orders.CountAsync()));
    }

    [Theory]
    [InlineData("What is the approval process?", true)]
    [InlineData("I need 1 quantum flux capacitor", false)]
    public async Task What_is_not_governed_is_not_recorded_as_governed(string message, bool question)
    {
        using var w = await OrderWorld.StartAsync();
        if (question)
        {
            w.App.Model.Normalize = _ => new NormalizedRequestDraft { Intent = "Question" };
            await w.Requester.PostAsync("/api/procurement/runs", new { message, industryCode = "general", costCentreCode = CostCentre });
        }
        else
        {
            var (_, run) = await AskAsync(w, "quantum flux capacitor", 1, message);
            Assert.Equal("NoEligibleCandidates", Text(run, "status"));
        }

        Assert.Equal(0, await w.DbAsync(db => db.AuditEvents.CountAsync()));
        Assert.Equal(0, Registered(w));
    }

    // ------------------------------------------------------------------ the order that comes of it

    [Fact]
    public async Task An_order_and_the_request_it_came_from_are_found_together()
    {
        using var w = await OrderWorld.StartAsync();
        await AskForMopHeadsAsync(w);
        w.App.Model.Normalize = _ => new NormalizedRequestDraft { ItemDescription = "A4 copy paper", Quantity = 10 };
        var id = await w.RecommendAsync();
        var order = await w.SubmitAsync(id);
        var number = order.GetProperty("summary").GetProperty("orderNumber").GetString();

        var trail = Events(await ReadAsync(w, $"?take=100&sort=oldest&orderNumber={number}"));

        Assert.Equal([.. Trail, "RecommendationCleared", "OrderCreated", "OrderSubmitted", "GovernanceEvaluationStarted", "GovernanceEvaluationCompleted", "EnteredApprovalQueue"], trail.Select(e => Text(e, "eventType")));
        Assert.All(trail, e => Assert.Equal(Id(order), e.GetProperty("orderId").GetInt32()));
        Assert.Equal([.. Enumerable.Repeat("REQ-" + id, 4), .. Enumerable.Repeat<string?>(null, 5)], trail.Select(e => Text(e, "requestId")));

        // The reference of a request, whole or as the page shows it, finds only that request.
        Assert.Equal(4, Events(await ReadAsync(w, "?orderNumber=REQ-" + id)).Count);
        Assert.Equal(4, Events(await ReadAsync(w, "?orderNumber=req-" + id[..8])).Count);
        Assert.Empty(Events(await ReadAsync(w, "?orderNumber=REQ-" + id[..7]))); // too short to mean one request

        // The evidence of the order is what it was: the events of the request are not mixed into it.
        var evidence = await w.EvidenceAsync(order);
        Assert.Equal(("Verified", 5), (Text(evidence, "overall"), evidence.GetProperty("events").GetArrayLength()));
    }

    [Theory]
    [InlineData("stale", HttpStatusCode.Conflict, "RECOMMENDATION_STALE")]
    [InlineData("changed", HttpStatusCode.Conflict, "RECOMMENDATION_INTEGRITY_FAILED")]
    public async Task A_submission_that_is_refused_before_there_is_an_order_is_recorded(string cause, HttpStatusCode expected, string code)
    {
        using var w = await OrderWorld.StartAsync();
        var id = await w.RecommendAsync();
        if (cause == "stale")
        {
            await w.ChangeAsync(async db => { foreach (var p in await db.Products.ToListAsync()) { p.UnitPriceCents += 1; } });
        }
        else
        {
            w.Sql("UPDATE Recommendations SET ProposalJson = replace(ProposalJson, '\"Quantity\":10', '\"Quantity\":90')");
        }

        var (status, _) = await w.Requester.PostAsync("/api/orders", new { recommendationId = id, purpose = "Office supplies" });

        Assert.Equal(expected, status);
        Assert.Equal(0, await w.DbAsync(db => db.Orders.CountAsync()));
        var refused = Assert.Single(Events(await ReadAsync(w, "?eventType=OrderSubmissionRefused")));
        Assert.Equal(("Refused", code, "Requester", "REQ-" + id), (Text(refused, "outcome"), Text(refused, "reasonCode"), Text(refused, "actor"), Text(refused, "requestId")));
    }

    [Fact]
    public async Task A_submission_for_a_cost_centre_outside_the_scope_is_recorded_and_a_wrong_form_is_not()
    {
        using var w = await OrderWorld.StartAsync();
        using var second = await w.App.SignedInAsync(HumanRoles.Requester, "two@example.test", ("Manufacturing", CostCentre, null), ("Sales", "SAL-001", null));
        var (_, run) = await second.PostAsync("/api/procurement/runs", new { message = "I need 10 reams of A4 copy paper", industryCode = "general" });
        var id = Text(run, "recommendationId");
        Assert.Contains("PRE-01", Text(Assert.Single(Events(await ReadAsync(w, "?eventType=RecommendationBlocked"))), "reasonCode")!); // nobody said who pays

        Assert.Equal(HttpStatusCode.BadRequest, (await second.PostAsync("/api/orders", new { recommendationId = id, purpose = "Office" })).Status);
        Assert.Empty(Events(await ReadAsync(w, "?eventType=OrderSubmissionRefused")));
        Assert.Equal(HttpStatusCode.Forbidden, (await second.PostAsync("/api/orders", new { recommendationId = id, purpose = "Office", costCentreCode = "MNT-001" })).Status);

        Assert.Equal("NOT_ALLOWED", Text(Assert.Single(Events(await ReadAsync(w, "?eventType=OrderSubmissionRefused"))), "reasonCode"));
    }

    [Fact]
    public async Task A_refused_cancellation_and_a_refused_check_are_recorded_with_the_order()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.DoAsync(w.Approver, await w.SubmitAsync(), "reject", "Not needed");

        Assert.Equal(HttpStatusCode.Conflict, (await w.ActAsync(w.Requester, order, "cancel")).Status);
        Assert.Equal(HttpStatusCode.Conflict, (await w.ActAsync(w.Requester, order, "evaluate")).Status);

        Assert.Equal(["CANNOT_CANCEL", "NOT_AWAITING_GOVERNANCE"], Events(await ReadAsync(w, "?eventType=OrderActionRefused&sort=oldest")).Select(e => Text(e, "reasonCode")));
        Assert.Equal("Rejected", Status(await w.ReadAsync(w.Requester, order)));
    }

    [Theory]
    [InlineData("INSERT INTO BudgetCommitments (AllocationId, Reference, AmountCents, Currency, Status, CreatedAtUtc, UpdatedAtUtc) SELECT Id, 'TEST-1', 100, 'NZD', 'Committed', PeriodStart, PeriodStart FROM BudgetAllocations WHERE CostCentreCode = 'MFG-001'", "BUDGET_CHANGED")]
    [InlineData("UPDATE BudgetAllocations SET IsActive = 0 WHERE CostCentreCode = 'MFG-001'", "BUDGET_UNAVAILABLE")]
    public async Task An_approval_that_stops_because_the_budget_moved_during_the_check_is_recorded(string meanwhile, string code)
    {
        OrderWorld? world = null;
        var on = false;
        using var w = world = await OrderWorld.StartAsync(configure: app => app.ServiceChanges.Add(s => s.AddScoped<IProposalGovernanceGate>(p =>
            new Watched(ActivatorUtilities.CreateInstance<ProposalGovernanceGate>(p), after: () => { if (on) { world!.Sql(meanwhile); } }))));
        var order = await w.SubmitAsync();
        on = true;

        var (status, _) = await w.ActAsync(w.Approver, order, "approve");

        Assert.Equal(HttpStatusCode.Conflict, status);
        var refused = Assert.Single(Events(await ReadAsync(w, "?eventType=OrderActionRefused")));
        Assert.Equal((code, "Approver", "Verified"), (Text(refused, "reasonCode"), Text(refused, "actor"), Text(refused, "evidenceState")));
        Assert.Equal("PendingApproval", Status(await w.ReadAsync(w.Approver, order)));
        Assert.Equal(0, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
    }

    // ------------------------------------------------------------------ failures

    [Fact]
    public async Task Without_a_trustworthy_ledger_a_good_recommendation_cannot_be_submitted_and_the_loss_is_reported()
    {
        using var w = await OrderWorld.StartAsync();
        await w.RecommendAsync();
        var ledger = File.ReadAllBytes(w.LedgerPath);
        File.WriteAllBytes(w.LedgerPath, ledger[..^20]);

        var (status, run) = await AskAsync(w, "A4 copy paper", 10, "I need 10 reams of A4 copy paper");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(JsonValueKind.Null, run.GetProperty("recommendationId").ValueKind);
        Assert.False(run.GetProperty("outcome").GetProperty("canSubmit").GetBoolean());
        Assert.Equal("NotVerified", Text(run.GetProperty("outcome"), "state"));
        Assert.Equal(1, await w.DbAsync(db => db.Recommendations.CountAsync())); // the first one only
        Assert.Equal(4, await w.DbAsync(db => db.AuditEvents.CountAsync())); // no row pretends to have evidence
        Assert.Equal(HttpStatusCode.NotFound, (await w.Requester.PostAsync("/api/orders", new { recommendationId = Text(run, "runId"), purpose = "Office" })).Status);
        Assert.True((await w.Auditor.GetAsync("/api/audit/security-events?type=EvidenceLedgerFailure")).Json.ToString().Contains("REQ-", StringComparison.Ordinal));

        // A refusal is still a refusal.
        var (_, mop) = await AskForMopHeadsAsync(w);
        Assert.Equal("CannotProceed", Text(mop.GetProperty("outcome"), "state"));

        // Nothing was repaired or rewritten, and after the operator has put the file back, everything goes on.
        Assert.Equal(ledger[..^20], File.ReadAllBytes(w.LedgerPath));
        File.WriteAllBytes(w.LedgerPath, ledger);
        w.App.Model.Normalize = _ => new NormalizedRequestDraft { ItemDescription = "A4 copy paper", Quantity = 10 };
        await w.RecommendAsync();
        Assert.Equal("Verified", Text(await ReadAsync(w), "ledgerState"));
    }

    /// <summary>Makes the database refuse one kind of event, after the ledger already has it.</summary>
    internal sealed class RefuseRow : SaveChangesInterceptor
    {
        public string? Type { get; set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            Type is not null && eventData.Context!.ChangeTracker.Entries<AuditEvent>().Any(e => e.State == EntityState.Added && e.Entity.EventType == Type)
                ? throw new DbUpdateException("the disk is full")
                : base.SavingChangesAsync(eventData, result, cancellationToken);
    }

    [Fact]
    public async Task What_the_database_loses_after_the_ledger_has_it_is_shown_as_unconfirmed_and_cannot_be_submitted()
    {
        var refuse = new RefuseRow { Type = "RecommendationCleared" };
        using var w = await OrderWorld.StartAsync(configure: app => app.ServiceChanges.Add(s => s.ConfigureDbContext<ProcurementDbContext>(o => o.AddInterceptors(refuse))));

        var (status, run) = await AskAsync(w, "A4 copy paper", 10, "I need 10 reams of A4 copy paper");

        refuse.Type = null;
        Assert.Equal((HttpStatusCode.OK, JsonValueKind.Null), (status, run.GetProperty("recommendationId").ValueKind));
        Assert.Equal((2, 0), await w.DbAsync(async db => (await db.AuditEvents.CountAsync(), await db.Recommendations.CountAsync())));
        var page = await ReadAsync(w, "?evidence=Unconfirmed&sort=oldest");
        Assert.Equal("Verified", Text(page, "ledgerState"));
        Assert.Equal(["GovernanceEvaluationCompleted", "RecommendationCleared", "TransitionNotApplied", "TransitionNotApplied"], Events(page).Select(e => Text(e, "eventType")));
        Assert.All(Events(page), e => Assert.Equal(JsonValueKind.Null, e.GetProperty("outcome").ValueKind)); // nothing unconfirmed is presented as a result
        Assert.Contains("NOT_RECORDED", (await w.Auditor.GetAsync("/api/audit/security-events?type=EvidenceLedgerFailure")).Json.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task Events_that_could_not_be_written_at_the_start_are_written_with_the_result()
    {
        var refuse = new RefuseRow { Type = "GovernanceEvaluationStarted" };
        using var w = await OrderWorld.StartAsync(configure: app =>
        {
            app.ServiceChanges.Add(s => s.ConfigureDbContext<ProcurementDbContext>(o => o.AddInterceptors(refuse)));
            app.ServiceChanges.Add(s => s.AddScoped<IProposalGovernanceGate>(p => new Watched(ActivatorUtilities.CreateInstance<ProposalGovernanceGate>(p), before: () => refuse.Type = null)));
        });

        var id = await w.RecommendAsync();

        Assert.NotNull(id);
        var verified = Events(await ReadAsync(w, "?evidence=Verified&sort=oldest")).Select(e => Text(e, "eventType"));
        Assert.Equal([.. Trail, "RecommendationCleared"], verified);
    }

    /// <summary>The real gate, with something that happens just before or just after it works.</summary>
    internal sealed class Watched(IProposalGovernanceGate real, Action? before = null, Action? after = null) : IProposalGovernanceGate
    {
        public Task<ProposalGovernanceSummary> EvaluateAsync(ProcurementRunState run, CancellationToken cancellationToken) => WithAsync(() => real.EvaluateAsync(run, cancellationToken));

        public Task<ProposalGovernanceSummary> EvaluateProposalAsync(Procurement.Governance.Models.GovernanceProposal proposal, CancellationToken cancellationToken) =>
            WithAsync(() => real.EvaluateProposalAsync(proposal, cancellationToken));

        private async Task<ProposalGovernanceSummary> WithAsync(Func<Task<ProposalGovernanceSummary>> evaluate)
        {
            before?.Invoke();
            var result = await evaluate();
            after?.Invoke();
            return result;
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_check_that_is_interrupted_is_recorded_as_one_without_a_result(bool ready)
    {
        using var w = await OrderWorld.StartAsync(configure: app => app.ServiceChanges.Add(s => s.AddScoped<IProposalGovernanceGate>(p => new Leaving(p.GetRequiredService<Microsoft.AspNetCore.Http.IHttpContextAccessor>()))));
        w.App.Model.Normalize = _ => new NormalizedRequestDraft { ItemDescription = ready ? "A4 copy paper" : "microfibre mop heads", Quantity = 2 };

        try
        {
            await w.Requester.PostAsync("/api/procurement/runs", new { message = "I need 2 of them", industryCode = "general", costCentreCode = CostCentre });
        }
        catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or IOException or JsonException)
        {
            // The connection was closed on purpose.
        }

        for (var i = 0; i < 100 && await w.DbAsync(db => db.AuditEvents.CountAsync()) < 3; i++)
        {
            await Task.Delay(50); // the server finishes the record after the connection has gone
        }

        Assert.Equal(Trail, await TypesAsync(w));
        var last = Events(await ReadAsync(w))[0];
        Assert.Equal(("Unavailable", "EVALUATION_INTERRUPTED", "Verified"), (Text(last, "outcome"), Text(last, "reasonCode"), Text(last, "evidenceState")));
        Assert.Equal(0, await w.DbAsync(db => db.Recommendations.CountAsync()));
    }

    /// <summary>The browser goes away while governance is working.</summary>
    internal sealed class Leaving(Microsoft.AspNetCore.Http.IHttpContextAccessor http) : IProposalGovernanceGate
    {
        public Task<ProposalGovernanceSummary> EvaluateAsync(ProcurementRunState run, CancellationToken cancellationToken) => GoneAsync(cancellationToken);

        public Task<ProposalGovernanceSummary> EvaluateProposalAsync(Procurement.Governance.Models.GovernanceProposal proposal, CancellationToken cancellationToken) => GoneAsync(cancellationToken);

        private async Task<ProposalGovernanceSummary> GoneAsync(CancellationToken cancellationToken)
        {
            http.HttpContext!.Abort();
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("not reached");
        }
    }

    [Fact]
    public async Task A_governance_error_is_recorded_as_unavailable_and_never_as_cleared()
    {
        using var w = await OrderWorld.StartAsync(configure: app => app.ServiceChanges.Add(s => s.AddScoped<IProposalGovernanceGate>(_ => new Broken())));

        await AskAsync(w, "A4 copy paper", 10, "I need 10 reams of A4 copy paper");
        await AskForMopHeadsAsync(w);

        Assert.All(Events(await ReadAsync(w, "?eventType=GovernanceEvaluationCompleted")), e => Assert.Equal(("Unavailable", "GOVERNANCE_UNAVAILABLE"), (Text(e, "outcome"), Text(e, "reasonCode"))));
        // Without a decision there is no INV-01 to name. The backend's own reason is recorded under its own name.
        Assert.Equal(["GOVERNANCE_UNAVAILABLE", "GOVERNANCE_UNAVAILABLE, SUPPLIER_NOT_ELIGIBLE"], Events(await ReadAsync(w, "?eventType=RecommendationBlocked&sort=oldest")).Select(e => Text(e, "reasonCode")));
        Assert.Empty(Events(await ReadAsync(w, "?eventType=RecommendationCleared")));
    }

    private sealed class Broken : IProposalGovernanceGate
    {
        public Task<ProposalGovernanceSummary> EvaluateAsync(ProcurementRunState run, CancellationToken cancellationToken) => throw new InvalidOperationException("broken");

        public Task<ProposalGovernanceSummary> EvaluateProposalAsync(Procurement.Governance.Models.GovernanceProposal proposal, CancellationToken cancellationToken) => throw new InvalidOperationException("broken");
    }

    // ------------------------------------------------------------------ repeated and simultaneous requests

    [Fact]
    public async Task Sending_the_same_message_again_adds_no_event()
    {
        using var w = await OrderWorld.StartAsync();
        var (_, first) = await AskAsync(w, "microfibre mop heads", 2, MopRequest, messageId: "message-0000-0001");
        var before = await w.DbAsync(db => db.AuditEvents.CountAsync());

        var (status, second) = await AskAsync(w, "microfibre mop heads", 2, MopRequest, messageId: "message-0000-0001", conversation: Text(first, "conversationId"));

        Assert.Equal((HttpStatusCode.OK, Text(first, "runId")), (status, Text(second, "runId")));
        Assert.Equal((4, 4), (before, await w.DbAsync(db => db.AuditEvents.CountAsync())));
        Assert.Equal(1, Registered(w));
    }

    [Fact]
    public async Task Requests_at_the_same_time_each_leave_one_whole_trail_in_one_unbroken_chain()
    {
        const int People = 8;
        using var w = await OrderWorld.StartAsync();
        w.App.Model.Normalize = input => new NormalizedRequestDraft { ItemDescription = input.Message.Contains("mop", StringComparison.Ordinal) ? "microfibre mop heads" : "A4 copy paper", Quantity = 2 };

        var answers = await Task.WhenAll(Enumerable.Range(0, People).Select(i =>
            w.Requester.PostAsync("/api/procurement/runs", new { message = i % 2 == 0 ? MopRequest : "I need 2 reams of A4 copy paper", industryCode = "general", costCentreCode = CostCentre })));

        Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.Status));
        var page = await ReadAsync(w, "?take=100&sort=oldest");
        Assert.Equal((People * 4, 0, 0, 0), (page.GetProperty("summary").GetProperty("verified").GetInt32(), page.GetProperty("summary").GetProperty("altered").GetInt32(),
            page.GetProperty("summary").GetProperty("unconfirmed").GetInt32(), page.GetProperty("summary").GetProperty("unavailable").GetInt32()));
        Assert.Equal(Enumerable.Range(0, People * 4), Events(page).Select(e => e.GetProperty("sequence").GetInt32()));
        var trails = Events(page).GroupBy(e => Text(e, "requestId")).ToDictionary(g => g.Key!, g => g.Select(e => Text(e, "eventType")).ToList());
        Assert.Equal(People, trails.Count);
        Assert.All(answers, a => Assert.Equal([.. Trail, Text(a.Json, "status") == "ProposalReady" ? "RecommendationCleared" : "RecommendationBlocked"], trails["REQ-" + Text(a.Json, "runId")]));
    }

    // ------------------------------------------------------------------ changes from outside

    [Theory]
    [InlineData("UPDATE AuditEvents SET Outcome = 'Allowed' WHERE EventType = 'RecommendationBlocked'", "Altered")]
    [InlineData("UPDATE AuditEvents SET Summary = 'fine' WHERE EventType = 'RecommendationBlocked'", "Altered")]
    [InlineData("UPDATE AuditEvents SET DetailsJson = replace(DetailsJson, 'Suspended', 'Approved') WHERE EventType = 'RecommendationBlocked'", "Altered")]
    [InlineData("UPDATE AuditEvents SET DetailsJson = NULL WHERE EventType = 'RecommendationBlocked'", "Altered")]
    [InlineData("DELETE FROM AuditEvents WHERE EventType = 'RecommendationBlocked'", "Unconfirmed")]
    public async Task A_changed_or_removed_refusal_is_noticed(string sql, string expected)
    {
        using var w = await OrderWorld.StartAsync();
        await AskForMopHeadsAsync(w);

        w.Sql(sql);

        var blocked = Assert.Single(Events(await ReadAsync(w, "?eventType=RecommendationBlocked")));
        Assert.Equal((expected, JsonValueKind.Null), (Text(blocked, "evidenceState"), blocked.GetProperty("outcome").ValueKind));
        var detail = await ReadAsync(w, "/" + blocked.GetProperty("sequence").GetInt32());
        Assert.Equal(("Blocked", "INV-01"), (Text(detail.GetProperty("recorded"), "outcome"), Text(detail.GetProperty("recorded"), "reasonCode"))); // the ledger still says it
        Assert.Equal(3, (await ReadAsync(w)).GetProperty("summary").GetProperty("verified").GetInt32());
    }

    [Fact]
    public async Task A_changed_ledger_is_not_shown_as_anything_and_the_rows_count_as_unavailable()
    {
        using var w = await OrderWorld.StartAsync();
        await AskForMopHeadsAsync(w);
        File.WriteAllText(w.LedgerPath, File.ReadAllText(w.LedgerPath).Replace("\"INV-01\"", "\"INV-02\"", StringComparison.Ordinal));

        var page = await ReadAsync(w);

        Assert.Equal("Altered", Text(page, "ledgerState"));
        Assert.Empty(Events(page));
        var summary = page.GetProperty("summary");
        Assert.Equal((JsonValueKind.Null, 4), (summary.GetProperty("verified").ValueKind, summary.GetProperty("unavailable").GetInt32()));
        Assert.All(summary.GetProperty("unavailableEvents").EnumerateArray(), e => Assert.StartsWith("REQ-", Text(e, "requestId"), StringComparison.Ordinal));
    }

    [Fact]
    public async Task Ledger_entries_of_orders_have_the_fields_they_always_had()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();

        var payloads = File.ReadAllLines(w.LedgerPath).Select(l => JsonDocument.Parse(l).RootElement.GetProperty("payload")).ToList();

        string[] order = ["actorId", "actorRole", "correlationId", "decisionId", "eventId", "eventType", "ledgerId", "occurredAt", "orderNumber", "orderVersion", "outcome", "reasonCode", "recordHash", "schema", "snapshotHash"];
        Assert.All(payloads.Where(p => Text(p, "schema") == "order-event/1"), p => Assert.Equal(order, p.EnumerateObject().Select(x => x.Name).Order(StringComparer.Ordinal)));
        Assert.Equal((4, 5), (payloads.Count(p => Text(p, "schema") == "request-event/1"), payloads.Count(p => Text(p, "schema") == "order-event/1")));
        Assert.All(payloads.Where(p => Text(p, "schema") == "request-event/1"), p => Assert.False(p.TryGetProperty("orderNumber", out _))); // a request is never written as an order
    }

    // ------------------------------------------------------------------ who may see it

    [Fact]
    public async Task Only_an_Auditor_with_the_scope_sees_the_events_of_a_request()
    {
        using var w = await OrderWorld.StartAsync();
        await AskForMopHeadsAsync(w);
        await AskAsync(w, "microfibre mop heads", 2, MopRequest, costCentre: "NO-SUCH-CC"); // nobody's cost centre
        var sequence = Events(await ReadAsync(w))[^1].GetProperty("sequence").GetInt32();
        using var administrator = await w.App.SignedInAsync(HumanRoles.Administrator, "administrator@example.test");
        using var same = await w.App.SignedInAsync(HumanRoles.Auditor, "same@example.test", ("Manufacturing", CostCentre, null));
        using var department = await w.App.SignedInAsync(HumanRoles.Auditor, "department@example.test", ("Manufacturing", AccessGrant.Any, null));
        using var other = await w.App.SignedInAsync(HumanRoles.Auditor, "other@example.test", ("Manufacturing", "MNT-001", null));
        using var none = await w.App.SignedInAsync(HumanRoles.Auditor, "none@example.test");
        using var stranger = w.App.Open();

        foreach (var person in new[] { w.Requester, w.Approver, administrator })
        {
            Assert.Equal((HttpStatusCode.Forbidden, HttpStatusCode.Forbidden), (await person.StatusAsync(Ledger), await person.StatusAsync($"{Ledger}/{sequence}")));
        }

        Assert.Equal(HttpStatusCode.Unauthorized, await stranger.StatusAsync(Ledger));
        Assert.Equal(8, Events(await ReadAsync(w)).Count); // the whole organisation, also what belongs to no part of it
        Assert.Equal(4, Events(await ReadAsync(w, who: same)).Count);
        Assert.Equal(4, Events(await ReadAsync(w, who: department)).Count);
        foreach (var person in new[] { other, none })
        {
            var page = await ReadAsync(w, who: person);
            Assert.Empty(Events(page));
            Assert.Empty(page.GetProperty("summary").GetProperty("eventTypes").EnumerateArray()); // not even that something happened
            Assert.Equal(HttpStatusCode.NotFound, await person.StatusAsync($"{Ledger}/{sequence}"));
        }

        // A changed row cannot bring an event to an Auditor of another part.
        w.Sql("UPDATE AuditEvents SET DetailsJson = replace(DetailsJson, 'MFG-001', 'MNT-001')");
        var after = await ReadAsync(w, who: other);
        Assert.Empty(Events(after));
        Assert.Equal(0, after.GetProperty("summary").GetProperty("unavailable").GetInt32());
    }

    [Fact]
    public async Task The_requester_is_told_the_reason_in_business_words_and_nothing_about_the_evidence()
    {
        using var w = await OrderWorld.StartAsync();

        var (_, run) = await AskForMopHeadsAsync(w);

        var text = run.ToString();
        Assert.Contains("currently suspended", text, StringComparison.Ordinal);
        Assert.All(new[] { "INV-", "PRE-", "REQ-", "governedCandidates", "RecommendationBlocked", "ledger", "decisionId" }, s => Assert.DoesNotContain(s, text, StringComparison.OrdinalIgnoreCase));
        var saved = await w.DbAsync(db => db.ChatMessages.Where(m => m.RunResponseJson != null).Select(m => m.RunResponseJson!).SingleAsync());
        Assert.DoesNotContain("governedCandidates", saved, StringComparison.OrdinalIgnoreCase);
    }
}
