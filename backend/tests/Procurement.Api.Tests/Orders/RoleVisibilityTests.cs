using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Procurement.Api.Agent;
using Procurement.Api.Tests.Identity;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Identity;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

/// <summary>
/// What each role gets from the server. A page that hides something proves nothing, so every test here reads the answers of the real API: a requester gets outcomes in business words,
/// an approver gets what the decision needs, and the Auditor gets everything that was recorded.
/// </summary>
public sealed class RoleVisibilityTests
{
    /// <summary>
    /// Names and values that belong to the Auditor. The status values of the order life cycle ("GovernanceDenied") are not among them: they are the contract of the orders API, and the
    /// page shows other words for them.
    /// </summary>
    private const string Internal =
        "(?i)\\b(INV|PRE)-\\d|gamma|\\bVSL\\b|pre-?node|invariant|headroom|verbaledger|\"conditions\"|\"findings\"|\"audit\"|decisionId|registerStatus|persistenceStatus|signature|signingKey" +
        "|checkpoint|ledger|snapshot integrity|does not match its recorded hash|Governance (?:check|clear|did|does|no longer|is|could)|GovernanceEvaluation|\"reasonCode\":\"";

    private static JsonElement Outcome(JsonElement run) => run.GetProperty("outcome");

    private static string State(JsonElement run) => Outcome(run).GetProperty("state").GetString()!;

    private static bool CanSubmit(JsonElement run) => Outcome(run).GetProperty("canSubmit").GetBoolean();

    private static string[] Reasons(JsonElement holder) =>
        holder.GetProperty("reasons").EnumerateArray().Select(r => $"{r.GetProperty("title").GetString()} {r.GetProperty("message").GetString()}").ToArray();

    private static async Task<JsonElement> AskAsync(OrderWorld w, Browser? who = null)
    {
        var (status, json) = await (who ?? w.Requester).PostAsync("/api/procurement/runs", new { message = "I need 10 reams of A4 copy paper", industryCode = "general" });
        Assert.True(status == HttpStatusCode.OK, json.ToString());
        return json;
    }

    private static Task PaperAsync(OrderWorld w, Action<Product> change) =>
        w.ChangeAsync(async db => change(await db.Products.Include(p => p.Supplier).SingleAsync(p => p.Sku == "OFF-PAPER-A4-500")));

    private static Task RemainingBudgetAsync(OrderWorld w, long cents) =>
        w.ChangeAsync(async db => (await db.BudgetAllocations.SingleAsync(a => a.CostCentreCode == CostCentre)).AllocatedCents = 3_000_000 + cents);

    private static Task ForgetReservationsAsync(OrderWorld w) => w.DbAsync(async db =>
    {
        await db.StockReservations.Where(r => r.Product.Sku == "OFF-PAPER-A4-500").ExecuteDeleteAsync();
        return await db.StockReservationCheckpoints.Where(c => c.Product.Sku == "OFF-PAPER-A4-500").ExecuteDeleteAsync();
    });

    // ---------- the requester: recommendations ----------

    [Fact]
    public async Task A_recommendation_that_passes_every_check_is_ready_and_is_not_called_approved()
    {
        using var w = await OrderWorld.StartAsync();

        var run = await AskAsync(w);

        Assert.Equal(("Ready", true), (State(run), CanSubmit(run)));
        Assert.Equal("Your recommendation is ready!", Outcome(run).GetProperty("title").GetString());
        Assert.Equal("We found a suitable product and everything is ready. You can submit this request for approval.", Outcome(run).GetProperty("message").GetString());
        Assert.DoesNotContain("approved", Outcome(run).ToString(), StringComparison.OrdinalIgnoreCase);
        Assert.False(run.TryGetProperty("governance", out _));
        Assert.DoesNotMatch(Internal, run.ToString());
    }

    [Fact]
    public async Task A_budget_that_is_too_small_is_explained_with_both_amounts_and_cannot_be_submitted()
    {
        using var w = await OrderWorld.StartAsync();
        await RemainingBudgetAsync(w, 5_000);

        var run = await AskAsync(w);

        Assert.Equal(("CannotProceed", false), (State(run), CanSubmit(run)));
        Assert.Equal(["This purchase exceeds your available budget. The requested total is NZ$89.90, but cost centre MFG-001 has NZ$50.00 remaining."], Reasons(Outcome(run)));
        Assert.Contains("Reduce the quantity, choose a lower-cost alternative or contact your manager.", Outcome(run).GetProperty("nextSteps").ToString());
        Assert.DoesNotMatch(Internal, run.ToString());
    }

    [Theory]
    [InlineData(0, "has no budget remaining")]
    [InlineData(9_500, "This purchase would use almost all of your remaining budget.")] // enough for the price, but not for the margin that must stay free
    public async Task The_other_budget_failures_are_not_described_as_something_they_are_not(long remaining, string expected)
    {
        using var w = await OrderWorld.StartAsync();
        await RemainingBudgetAsync(w, remaining);
        var run = await AskAsync(w);
        Assert.Equal("CannotProceed", State(run));
        Assert.Contains(expected, Assert.Single(Reasons(Outcome(run))));
    }

    [Fact]
    public async Task Reserved_stock_is_explained_with_what_is_really_available()
    {
        using var w = await OrderWorld.StartAsync();
        await w.ChangeAsync(async db =>
        {
            var paper = await db.Products.SingleAsync(p => p.Sku == "OFF-PAPER-A4-500");
            await db.StockReservations.Where(r => r.ProductId == paper.Id).ExecuteDeleteAsync();
            (await db.StockReservationCheckpoints.SingleAsync(c => c.ProductId == paper.Id)).VerifiedAtUtc = DateTime.UtcNow; // somebody confirmed the reservations with this one
            db.StockReservations.Add(new StockReservation { ProductId = paper.Id, SupplierId = paper.SupplierId, Reference = "OTHER", Quantity = paper.StockQuantity - 8, UnitOfMeasure = paper.UnitOfMeasure, CreatedAtUtc = DateTime.UtcNow.AddHours(-1), UpdatedAtUtc = DateTime.UtcNow.AddHours(-1) });
        });

        var run = await AskAsync(w);

        Assert.Equal(("CannotProceed", false), (State(run), CanSubmit(run)));
        Assert.Equal(["Not enough stock is currently available. You requested 10 units, but only 8 are available."], Reasons(Outcome(run)));
        Assert.DoesNotMatch(Internal, run.ToString());
    }

    [Fact]
    public async Task Unknown_stock_is_said_to_be_unknown_and_never_to_be_zero()
    {
        using var w = await OrderWorld.StartAsync();
        await ForgetReservationsAsync(w);
        var unverified = await AskAsync(w);
        await PaperAsync(w, p => p.TracksStock = false);
        var untracked = await AskAsync(w);

        Assert.All([unverified, untracked], run =>
        {
            Assert.Equal(("NotVerified", false), (State(run), CanSubmit(run)));
            Assert.DoesNotMatch("(?i)out of stock|none is available|only 0", Outcome(run).ToString());
            Assert.DoesNotMatch(Internal, run.ToString());
        });
        Assert.Equal(["Stock availability could not be verified. We cannot verify the available stock for this product right now."], Reasons(Outcome(unverified)));
        Assert.Contains("is not recorded", Assert.Single(Reasons(Outcome(untracked))));
    }

    [Theory]
    [InlineData("suspended", "The supplier is currently suspended. Pacific Office Supplies Ltd cannot be used for procurement.")]
    [InlineData("inactive", "The product is not available. A4 copy paper, 500 sheets is not available for procurement.")]
    [InlineData("empty", "The product is out of stock. You requested 10 units of A4 copy paper, 500 sheets, but none is available.")]
    [InlineData("short", "Not enough stock is currently available. You requested 10 units of A4 copy paper, 500 sheets, but only 3 are available.")]
    public async Task When_nothing_can_be_recommended_the_reason_is_given(string change, string expected)
    {
        using var w = await OrderWorld.StartAsync();
        await PaperAsync(w, p =>
        {
            if (change == "suspended") { p.Supplier.ComplianceStatus = SupplierComplianceStatus.Suspended; }
            if (change == "inactive") { p.IsActive = false; }
            if (change == "empty") { p.StockQuantity = 0; }
            if (change == "short") { p.StockQuantity = 3; }
        });

        var run = await AskAsync(w);

        Assert.Equal("NoEligibleCandidates", run.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, run.GetProperty("recommendationId").ValueKind);
        Assert.DoesNotMatch(Internal, run.ToString());
        Assert.Equal(("CannotProceed", false), (State(run), CanSubmit(run)));
        Assert.Contains(expected, Reasons(Outcome(run)));
    }

    [Fact]
    public async Task A_missing_cost_centre_is_asked_for_and_nothing_else_is()
    {
        using var w = await OrderWorld.StartAsync();
        using var both = await w.App.SignedInAsync(HumanRoles.Requester, "both@example.test", ("Manufacturing", "MFG-001", null), ("Maintenance", "MNT-001", null));

        var run = await AskAsync(w, both);

        Assert.Equal(("CostCentreNeeded", true), (State(run), CanSubmit(run)));
        Assert.Equal("Choose the cost centre that pays, so that its budget can be checked.", Outcome(run).GetProperty("message").GetString());
        Assert.Empty(Reasons(Outcome(run)));
    }

    // ---------- the requester: a recommendation that is out of date ----------

    [Theory]
    [InlineData("price")]
    [InlineData("inactive")]
    [InlineData("suspended")]
    public async Task An_outdated_recommendation_says_so_everywhere_and_becomes_no_cleared_order(string change)
    {
        using var w = await OrderWorld.StartAsync();
        var run = await AskAsync(w);
        var id = run.GetProperty("recommendationId").GetString()!;
        await PaperAsync(w, p =>
        {
            if (change == "price") { p.UnitPriceCents += 100; }
            if (change == "inactive") { p.IsActive = false; }
            if (change == "suspended") { p.Supplier.ComplianceStatus = SupplierComplianceStatus.Suspended; }
        });

        var reopened = (await w.Requester.GetAsync($"/api/assistant/conversations/{run.GetProperty("conversationId").GetString()}")).Json.GetProperty("messages")[1];
        var listed = (await w.Requester.GetAsync("/api/recommendations")).Json[0];
        foreach (var shown in new[] { reopened.GetProperty("run"), listed })
        {
            Assert.Equal(("Outdated", false), (State(shown), CanSubmit(shown)));
            Assert.Contains("needs to be refreshed", Outcome(shown).GetProperty("title").GetString());
        }

        Assert.Equal(899, reopened.GetProperty("run").GetProperty("proposal").GetProperty("recommended").GetProperty("unitPriceCents").GetInt32()); // the history stays what it was

        // Sending it all the same, past the page, brings nothing to an approver.
        var (status, answer) = await w.Requester.PostAsync("/api/orders", new { recommendationId = id, purpose = "Sent without the page" });
        if (change == "suspended")
        {
            Assert.Equal((HttpStatusCode.OK, "GovernanceDenied"), (status, Status(answer)));
        }
        else
        {
            Refused((status, answer), HttpStatusCode.Conflict, "RECOMMENDATION_STALE");
            Assert.Contains("needs to be refreshed", answer.GetProperty("detail").GetString());
            Assert.Equal(0, await w.DbAsync(db => db.Orders.CountAsync()));
        }

        Assert.Empty((await w.Approver.GetAsync("/api/orders?status=PendingApproval")).Json.GetProperty("orders").EnumerateArray());
        Assert.DoesNotMatch(Internal, answer.ToString());
    }

    [Fact]
    public async Task Several_failures_are_reported_together_to_the_requester_and_with_the_codes_to_the_Auditor()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();
        await PaperAsync(w, p => p.Supplier.ComplianceStatus = SupplierComplianceStatus.Suspended);
        await RemainingBudgetAsync(w, 5_000);
        await ForgetReservationsAsync(w);

        var order = await w.SubmitAsync(recommendation);

        Assert.Equal("GovernanceDenied", Status(order));
        var progress = order.GetProperty("progress");
        Assert.Equal("This request could not proceed.", progress.GetProperty("title").GetString());
        Assert.Collection(Reasons(progress),
            r => Assert.StartsWith("The supplier is currently suspended.", r),
            r => Assert.StartsWith("This purchase exceeds your available budget.", r),
            r => Assert.StartsWith("Stock availability could not be verified.", r));
        Assert.True(progress.GetProperty("nextSteps").GetArrayLength() >= 3);
        Assert.DoesNotMatch(Internal, order.ToString());

        var recorded = (await w.ReadAsync(w.Auditor, order)).GetProperty("governance").GetProperty("conditions").EnumerateArray().Where(c => !c.GetProperty("passed").GetBoolean());
        Assert.Equal(["INV-01", "INV-04", "PRE-01", "PRE-02"], recorded.Select(c => c.GetProperty("code").GetString()!).Order());
    }

    // ---------- the requester: everything that is received ----------

    [Fact]
    public async Task Nothing_that_a_requester_receives_in_the_whole_life_of_an_order_names_the_internal_checks_or_evidence()
    {
        using var w = await OrderWorld.StartAsync();
        var run = await AskAsync(w);
        var conversation = run.GetProperty("conversationId").GetString();
        var order = await w.SubmitAsync(run.GetProperty("recommendationId").GetString());
        await w.SubmitAsync(run.GetProperty("recommendationId").GetString()); // again
        await w.Requester.GetAsync($"/api/assistant/conversations/{conversation}");
        await w.Approver.PostAsync($"/api/orders/{Id(order)}/review");
        await w.ActAsync(w.Requester, order, "execute"); // not approved yet: refused
        var approved = await w.DoAsync(w.Approver, order, "approve", "Within the plan");
        await w.DoAsync(w.Requester, approved, "execute");
        var cancelled = await w.SubmitAsync();
        await w.DoAsync(w.Requester, cancelled, "cancel", "Not needed");
        var rejected = await w.SubmitAsync();
        await w.DoAsync(w.Approver, rejected, "reject", "Not this year");
        foreach (var path in new[] { "/api/orders", "/api/orders/overview", "/api/recommendations", "/api/assistant/conversations", $"/api/orders/{Id(order)}", $"/api/orders/{Id(cancelled)}", $"/api/orders/{Id(rejected)}" })
        {
            Assert.Equal(HttpStatusCode.OK, await w.Requester.StatusAsync(path));
        }

        Assert.True(w.Requester.Received.Count > 15);
        Assert.All(w.Requester.Received, text => Assert.DoesNotMatch(Internal, text));

        // The story is there all the same, in words.
        var done = await w.ReadAsync(w.Requester, order);
        Assert.Equal(["Submitted", "Checks completed", "Sent for approval", "Submitted again", "Opened by an approver", "Approved", "Simulated purchase started", "Simulated purchase completed"],
            done.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("eventType").GetString()!));
        Assert.Equal("You cancelled this request.", (await w.ReadAsync(w.Requester, cancelled)).GetProperty("progress").GetProperty("title").GetString());
        var refusal = await w.ReadAsync(w.Requester, rejected);
        Assert.Equal(("Your request was rejected.", "Not this year"), (refusal.GetProperty("progress").GetProperty("title").GetString(), refusal.GetProperty("rejectionReason").GetString()));
        Assert.Equal(string.Empty, refusal.GetProperty("summary").GetProperty("snapshotHash").GetString()); // nothing can be done with it, so there is nothing to compare
        Assert.All(done.GetProperty("decisions").EnumerateArray(), d => Assert.Equal((string.Empty, JsonValueKind.Null), (d.GetProperty("approverUserId").GetString(), d.GetProperty("authorityLimitCents").ValueKind)));
    }

    [Fact]
    public async Task An_answer_that_was_saved_with_internal_names_is_read_without_them_and_the_record_stays()
    {
        using var w = await OrderWorld.StartAsync();
        w.App.Model.Answer = _ => new AnswerDraft { Answer = "INV-04 (Data validity) and PRE-02 failed: the VSL invariant needs a Gamma above 1.1." };
        var run = await AskAsync(w);
        w.App.Model.Normalize = _ => new NormalizedRequestDraft { Intent = "question" };
        var conversation = run.GetProperty("conversationId").GetString()!;

        var (_, answer) = await w.Requester.PostAsync("/api/procurement/runs", new { message = "Why?", industryCode = "general", conversationId = conversation });
        var reopened = (await w.Requester.GetAsync($"/api/assistant/conversations/{conversation}")).Json.GetProperty("messages")[3];

        const string plain = "information check and stock check failed: the procurement rules check needs a margin above 1.1.";
        Assert.Equal((plain, plain, plain), (answer.GetProperty("message").GetString(), reopened.GetProperty("content").GetString(), reopened.GetProperty("run").GetProperty("message").GetString()));
        Assert.Contains("INV-04", await w.DbAsync(db => db.ChatMessages.OrderByDescending(m => m.Id).Select(m => m.Content).FirstAsync()));
    }

    [Theory]
    [InlineData(ModelFailureKind.ProviderUnavailable, HttpStatusCode.ServiceUnavailable)]
    [InlineData(ModelFailureKind.NotConfigured, HttpStatusCode.ServiceUnavailable)]
    [InlineData(ModelFailureKind.MalformedOutput, HttpStatusCode.BadGateway)]
    public async Task When_the_assistant_is_unavailable_nothing_is_pretended_and_the_same_message_can_be_sent_again(ModelFailureKind kind, HttpStatusCode expected)
    {
        using var w = await OrderWorld.StartAsync();
        var works = w.App.Model.Normalize;
        w.App.Model.Normalize = _ => throw new ProcurementModelException(kind, "Set the key with user-secrets.");
        var conversation = (await w.Requester.PostAsync("/api/assistant/conversations", new { industryCode = "general" })).Json.GetProperty("id").GetString();
        var message = new { message = "I need 10 reams of A4 copy paper", industryCode = "general", conversationId = conversation, clientMessageId = Guid.NewGuid().ToString("N") };

        var (status, failed) = await w.Requester.PostAsync("/api/procurement/runs", message);

        Assert.Equal(expected, status);
        Assert.Equal("The procurement assistant is temporarily unavailable. Your request has not been submitted. Please try again shortly.", failed.GetProperty("detail").GetString());
        Assert.DoesNotContain("user-secrets", failed.ToString());
        Assert.Contains(w.App.Logs, l => l.Contains("Set the key with user-secrets.", StringComparison.Ordinal)); // the operator is told
        Assert.Equal((0, 0), (await w.DbAsync(db => db.Orders.CountAsync()), await w.DbAsync(db => db.Recommendations.CountAsync())));
        w.App.Model.Normalize = works;
        Assert.Equal("Ready", State((await w.Requester.PostAsync("/api/procurement/runs", message)).Json));
        var saved = (await w.Requester.GetAsync($"/api/assistant/conversations/{conversation}")).Json.GetProperty("messages");
        Assert.Equal(["User", "Assistant"], saved.EnumerateArray().Select(m => m.GetProperty("role").GetString()!));
    }

    // ---------- the approver ----------

    [Fact]
    public async Task An_approver_gets_what_the_decision_needs_and_not_the_technical_record()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();

        var seen = await w.ReadAsync(w.Approver, order);

        var summary = seen.GetProperty("summary");
        Assert.Equal(("PO-000001", "requester@example.test", "Manufacturing", CostCentre), (summary.GetProperty("orderNumber").GetString(), summary.GetProperty("requesterName").GetString(), summary.GetProperty("department").GetString(), summary.GetProperty("costCentreCode").GetString()));
        Assert.Equal(("A4 copy paper, 500 sheets", 10, 8_990), (summary.GetProperty("productName").GetString(), summary.GetProperty("quantity").GetInt32(), summary.GetProperty("totalCents").GetInt64()));
        Assert.Equal("Office supplies for the quarter", seen.GetProperty("purpose").GetString());
        Assert.True(seen.GetProperty("budget").GetProperty("remainingCents").GetInt64() > 0);
        Assert.True(seen.GetProperty("governance").GetProperty("cleared").GetBoolean());
        Assert.Equal(["Budget", "Information", "Order details", "Product", "Stock", "Supplier"], seen.GetProperty("checks").EnumerateArray().Select(c => c.GetProperty("name").GetString()!).Order());
        Assert.All(seen.GetProperty("checks").EnumerateArray(), c => Assert.True(c.GetProperty("passed").GetBoolean()));

        Assert.Equal((JsonValueKind.Null, 0), (seen.GetProperty("governance").GetProperty("decisionId").ValueKind, seen.GetProperty("governance").GetProperty("conditions").GetArrayLength()));
        Assert.DoesNotMatch("(?i)\\b(INV|PRE)-\\d|gamma|signature|ledger|registerStatus", seen.ToString());
        Assert.Equal(HttpStatusCode.Forbidden, await w.Approver.StatusAsync($"/api/orders/{Id(order)}/evidence"));
    }

    [Fact]
    public async Task An_approver_cannot_approve_what_no_longer_passes_and_is_told_why_in_words()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        await RemainingBudgetAsync(w, 5_000);

        var refused = await w.ActAsync(w.Approver, order, "approve");

        Refused(refused, HttpStatusCode.Conflict, "GOVERNANCE_DENIED");
        Assert.DoesNotMatch("(?i)headroom|cents|gamma", refused.Json.ToString());
        var now = await w.DbAsync(db => db.Orders.AsNoTracking().SingleAsync());
        Assert.Equal((OrderStatus.GovernanceDenied, 0), (now.Status, await w.DbAsync(db => db.ApprovalRecords.CountAsync())));
        Refused(await w.ActAsync(w.Approver, await w.ReadAsync(w.Auditor, order), "approve"), HttpStatusCode.Conflict, "NOT_PENDING_APPROVAL"); // there is no way around it
    }

    [Fact]
    public async Task An_approver_cannot_act_on_a_cancelled_order()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        await w.DoAsync(w.Requester, order, "cancel");

        foreach (var action in new[] { "approve", "reject" })
        {
            Refused(await w.ActAsync(w.Approver, order, action, "Late"), HttpStatusCode.Conflict, "NOT_PENDING_APPROVAL");
        }

        Assert.Equal(0, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
    }

    // ---------- the Auditor ----------

    [Fact]
    public async Task The_Auditor_keeps_the_complete_record_also_after_a_cancellation()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();
        var order = await w.SubmitAsync(recommendation);
        await w.SubmitAsync(recommendation); // a repeat, blocked
        await w.DoAsync(w.Requester, order, "cancel", "Not needed");

        var detail = await w.ReadAsync(w.Auditor, order);
        var conditions = detail.GetProperty("governance").GetProperty("conditions").EnumerateArray().ToList();
        Assert.Equal(["INV-01", "INV-02", "INV-03", "INV-04", "PRE-01", "PRE-02"], conditions.Select(c => c.GetProperty("code").GetString()!).Order());
        Assert.All(conditions.Where(c => c.GetProperty("code").GetString()!.StartsWith("PRE", StringComparison.Ordinal)), c => Assert.True(c.GetProperty("gamma").GetDouble() > c.GetProperty("requiredGamma").GetDouble()));
        Assert.True(Guid.TryParse(detail.GetProperty("governance").GetProperty("decisionId").GetString(), out _));
        var types = detail.GetProperty("history").EnumerateArray().Select(h => h.GetProperty("eventType").GetString()!).ToList();
        Assert.Contains("GovernanceEvaluationCompleted", types);
        Assert.Contains("DuplicateSubmissionBlocked", types);
        Assert.Contains("OrderCancelled", types);

        var evidence = await w.EvidenceAsync(order);
        Assert.Equal("Verified", evidence.GetProperty("overall").GetString());
        Assert.Equal(types.Count, evidence.GetProperty("events").GetArrayLength());
        Assert.NotEmpty(evidence.GetProperty("snapshot").GetString()!);
        Assert.Equal(HttpStatusCode.OK, await w.Auditor.StatusAsync("/api/audit/ledger-events"));
        Assert.Equal(HttpStatusCode.OK, await w.Auditor.StatusAsync("/api/governance"));
    }

    [Fact]
    public async Task The_Auditor_can_change_nothing()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        var before = File.ReadAllText(w.LedgerPath);
        var rows = await w.DbAsync(db => db.AuditEvents.CountAsync());

        foreach (var action in new[] { "approve", "reject", "execute", "cancel", "evaluate", "review" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await w.ActAsync(w.Auditor, order, action, "x")).Status);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await w.Auditor.PostAsync("/api/orders", new { recommendationId = "x", purpose = "x" })).Status);
        foreach (var path in new[] { $"/api/orders/{Id(order)}/evidence", "/api/audit/ledger-events", "/api/audit/ledger-events/1", "/api/governance", "/api/audit/compliance-report" })
        {
            foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
            {
                var status = (await w.Auditor.SendAsync(method, path, new { })).Status;
                Assert.True(status is HttpStatusCode.MethodNotAllowed or HttpStatusCode.NotFound or HttpStatusCode.Forbidden, $"{method} {path}: {status}");
            }
        }

        Assert.Equal((before, rows, "PendingApproval"), (File.ReadAllText(w.LedgerPath), await w.DbAsync(db => db.AuditEvents.CountAsync()), Status(await w.ReadAsync(w.Auditor, order))));
    }

    // ---------- who may ask at all ----------

    [Theory]
    [InlineData(HumanRoles.Requester)]
    [InlineData(HumanRoles.Approver)]
    [InlineData(HumanRoles.Administrator)]
    public async Task Only_the_Auditor_can_ask_for_evidence_and_ledger_records(string role)
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        using var admin = await w.App.SignedInAsync(HumanRoles.Administrator, "admin@example.test");
        var who = role switch { HumanRoles.Requester => w.Requester, HumanRoles.Approver => w.Approver, _ => admin };

        foreach (var path in new[] { $"/api/orders/{Id(order)}/evidence", "/api/audit/ledger-events", "/api/audit/ledger-events/1", $"/api/audit/ledger-events?orderNumber=PO-000001", "/api/audit/compliance-report", "/api/audit/security-events" })
        {
            var (status, json) = await who.GetAsync(path);
            Assert.True(status is HttpStatusCode.Forbidden or HttpStatusCode.NotFound, $"{role} {path}: {status}");
            Assert.DoesNotContain("PO-000001", json.ToString());
        }

        Assert.Equal(role == HumanRoles.Administrator ? HttpStatusCode.OK : HttpStatusCode.Forbidden, await who.StatusAsync("/api/governance"));
    }

    [Fact]
    public async Task Another_requesters_order_and_recommendation_cannot_be_reached()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();
        var order = await w.SubmitAsync(recommendation);
        using var other = await w.App.SignedInAsync(HumanRoles.Requester, "other@example.test", ("Manufacturing", CostCentre, null));

        Refused(await other.GetAsync($"/api/orders/{Id(order)}"), HttpStatusCode.NotFound, "ORDER_NOT_FOUND");
        Refused(await w.ActAsync(other, order, "cancel"), HttpStatusCode.NotFound, "ORDER_NOT_FOUND");
        Refused(await other.PostAsync("/api/orders", new { recommendationId = recommendation, purpose = "x" }), HttpStatusCode.NotFound, "RECOMMENDATION_NOT_FOUND");
    }
}
