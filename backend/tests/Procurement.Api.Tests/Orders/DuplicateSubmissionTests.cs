using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Api.Tests.Identity;
using Procurement.Governance.Models;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

/// <summary>
/// One recommendation becomes one order, however often, however fast and from wherever it is submitted. A new recommendation for the same product is a new request.
/// </summary>
public sealed class DuplicateSubmissionTests
{
    private static Task<(HttpStatusCode Status, JsonElement Json)> PostAsync(Browser who, string recommendation, string purpose = "Office supplies for the quarter") =>
        who.PostAsync("/api/orders", new { recommendationId = recommendation, purpose });

    private static Task<int> OrdersAsync(OrderWorld w) => w.DbAsync(db => db.Orders.CountAsync());

    private static Task<List<Procurement.Core.Domain.Entities.AuditEvent>> RepeatsAsync(OrderWorld w) =>
        w.DbAsync(db => db.AuditEvents.AsNoTracking().Where(e => e.EventType == "DuplicateSubmissionBlocked").OrderBy(e => e.Id).ToListAsync());

    [Fact]
    public async Task The_first_submission_makes_the_order_and_a_repeat_gives_the_same_one_unchanged()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();

        var (_, first) = await PostAsync(w.Requester, recommendation);
        var decision = (await w.ReadAsync(w.Auditor, first)).GetProperty("governance").GetProperty("decisionId").GetString();
        var (status, again) = await PostAsync(w.Requester, recommendation, "Another purpose, typed after a refresh");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.False(first.GetProperty("alreadySubmitted").GetBoolean());
        Assert.True(again.GetProperty("alreadySubmitted").GetBoolean());
        Assert.Equal("PO-000001", again.GetProperty("summary").GetProperty("orderNumber").GetString());
        foreach (var kept in new[] { "id", "status", "version", "snapshotHash", "updatedAtUtc", "governanceOutcome" })
        {
            Assert.Equal(first.GetProperty("summary").GetProperty(kept).ToString(), again.GetProperty("summary").GetProperty(kept).ToString());
        }

        Assert.Equal("Office supplies for the quarter", again.GetProperty("purpose").GetString());
        Assert.Equal(decision, (await w.ReadAsync(w.Auditor, again)).GetProperty("governance").GetProperty("decisionId").GetString());
        Assert.Equal(1, await OrdersAsync(w));
    }

    [Fact]
    public async Task Governance_names_the_duplicate_and_the_order_keeps_verified_evidence_of_it()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();
        var order = await w.SubmitAsync(recommendation);

        await PostAsync(w.Requester, recommendation);

        var repeat = Assert.Single(await RepeatsAsync(w));
        Assert.Equal(("Refused", "DUPLICATE_RECOMMENDATION", "GovernanceDecision"), (repeat.Outcome, repeat.ReasonCode, repeat.Category));
        Assert.Contains("Denied (INV-03)", repeat.Summary); // the budget, the supplier and the stock are still fine: only the repeat is refused
        Assert.Contains("already submitted as PO-000001", JsonDocument.Parse(repeat.DetailsJson!).RootElement.ToString());
        Assert.NotNull(repeat.LedgerSequence);

        var evidence = await w.EvidenceAsync(order);
        Assert.Equal("Verified", evidence.GetProperty("overall").GetString());
        var shown = evidence.GetProperty("events").EnumerateArray().Single(e => e.GetProperty("eventType").GetString() == "DuplicateSubmissionBlocked");
        Assert.Equal("Verified", shown.GetProperty("integrity").GetString());
        var detail = (await w.Auditor.GetAsync($"/api/audit/ledger-events/{repeat.LedgerSequence}")).Json.GetProperty("governance");
        Assert.Equal("Denied", detail.GetProperty("outcome").GetString());
        Assert.Contains(detail.GetProperty("conditions").EnumerateArray(), c => c.GetProperty("code").GetString() == "INV-03" && !c.GetProperty("passed").GetBoolean());

        // The human still decides, about the first and only order.
        Assert.Equal("PendingApproval", Status(await w.ReadAsync(w.Approver, order)));
        Assert.Equal("Approved", Status(await w.DoAsync(w.Approver, order, "approve")));
        Assert.Equal("Executed", Status(await w.DoAsync(w.Requester, await w.ReadAsync(w.Requester, order), "execute")));
    }

    [Fact]
    public async Task Many_submissions_at_the_same_time_make_one_order()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();

        var answers = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PostAsync(w.Requester, recommendation)));

        Assert.All(answers, a => Assert.Equal(HttpStatusCode.OK, a.Status));
        Assert.Single(answers.Select(a => Id(a.Json)).Distinct());
        Assert.Single(answers, a => !a.Json.GetProperty("alreadySubmitted").GetBoolean());
        Assert.Equal((1, 7), (await OrdersAsync(w), (await RepeatsAsync(w)).Count));
    }

    [Fact]
    public async Task An_order_made_by_another_process_between_the_look_and_the_write_is_found()
    {
        using var w = await OrderWorld.StartAsync();
        var other = Id(await w.SubmitAsync());
        var recommendation = await w.RecommendAsync();
        Task<(HttpStatusCode Status, JsonElement Json)> late;
        using (var connection = new SqliteConnection($"Data Source={Path.Combine(w.App.Folder, "procurement.db")};Pooling=False"))
        {
            connection.Open();
            using var writing = connection.BeginTransaction(); // the other process holds the write lock
            late = PostAsync(w.Requester, recommendation);
            await Task.Delay(1500); // this process has looked, found no order, and waits for the lock
            Assert.False(late.IsCompleted);
            using var command = connection.CreateCommand();
            command.Transaction = writing;
            command.CommandText = $"UPDATE Orders SET RecommendationId = '{recommendation}' WHERE Id = {other}";
            Assert.Equal(1, command.ExecuteNonQuery());
            writing.Commit();
        }

        var (status, json) = await late;

        Assert.True(status == HttpStatusCode.OK, json.ToString());
        Assert.Equal((other, true), (Id(json), json.GetProperty("alreadySubmitted").GetBoolean()));
        Assert.Equal(1, await OrdersAsync(w));
    }

    /// <summary>Governance that cannot answer the first time an order is checked, as when the connection breaks in the middle.</summary>
    private sealed class BrokenOnce(IProposalGovernanceGate real) : IProposalGovernanceGate
    {
        public static int Failures;

        public Task<ProposalGovernanceSummary> EvaluateAsync(ProcurementRunState run, CancellationToken cancellationToken) => real.EvaluateAsync(run, cancellationToken);

        public Task<ProposalGovernanceSummary> EvaluateProposalAsync(GovernanceProposal proposal, CancellationToken cancellationToken) =>
            Interlocked.Decrement(ref Failures) >= 0 ? throw new OperationCanceledException("the browser has gone") : real.EvaluateProposalAsync(proposal, cancellationToken);
    }

    [Fact]
    public async Task After_an_answer_that_never_arrived_the_retry_finds_the_order_and_it_can_go_on()
    {
        using var w = await OrderWorld.StartAsync(configure: app => app.ServiceChanges.Add(s => s.AddScoped<IProposalGovernanceGate>(sp =>
            new BrokenOnce(ActivatorUtilities.CreateInstance<ProposalGovernanceGate>(sp)))));
        var recommendation = await w.RecommendAsync();
        BrokenOnce.Failures = 1;
        await Assert.ThrowsAnyAsync<Exception>(async () => Assert.Equal(HttpStatusCode.OK, (await PostAsync(w.Requester, recommendation)).Status));
        BrokenOnce.Failures = 0;
        Assert.Equal(1, await OrdersAsync(w)); // it was made, but the requester does not know

        var (status, order) = await PostAsync(w.Requester, recommendation);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("GovernancePending", true), (Status(order), order.GetProperty("alreadySubmitted").GetBoolean())); // never taken as cleared
        Assert.Equal("PendingApproval", Status((await w.Requester.PostAsync($"/api/orders/{Id(order)}/evaluate", new { })).Json));
        Assert.Equal(1, await OrdersAsync(w));
    }

    [Fact]
    public async Task A_cancelled_order_is_not_brought_back_or_replaced_by_submitting_its_recommendation_again()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();
        var order = await w.SubmitAsync(recommendation);
        await w.DoAsync(w.Requester, order, "cancel");

        var (_, again) = await PostAsync(w.Requester, recommendation);

        Assert.Equal(("Cancelled", true), (Status(again), again.GetProperty("alreadySubmitted").GetBoolean()));
        Assert.Equal(1, await OrdersAsync(w));
    }

    [Fact]
    public async Task A_new_recommendation_for_the_same_product_is_a_new_request_and_is_cleared()
    {
        using var w = await OrderWorld.StartAsync();
        var first = await w.SubmitAsync();

        var second = await w.SubmitAsync(); // the same requester, product, supplier, quantity, cost centre and purpose, while the first one still waits

        Assert.NotEqual(Id(first), Id(second));
        Assert.Equal(("PendingApproval", "PendingApproval"), (Status(await w.ReadAsync(w.Requester, first)), Status(second)));
        Assert.True((await w.ReadAsync(w.Auditor, second)).GetProperty("governance").GetProperty("cleared").GetBoolean());
        Assert.False(second.GetProperty("alreadySubmitted").GetBoolean());
        Assert.Empty(await RepeatsAsync(w));
    }

    // ---------- what the assistant shows after a refresh ----------

    private static async Task<JsonElement> SavedAnswerAsync(OrderWorld w, string recommendation)
    {
        var id = (await w.Requester.GetAsync("/api/assistant/conversations")).Json.GetProperty("conversations")[0].GetProperty("id").GetString();
        var messages = (await w.Requester.GetAsync($"/api/assistant/conversations/{id}")).Json.GetProperty("messages");
        return messages.EnumerateArray().Single(m => m.GetProperty("run") is { ValueKind: JsonValueKind.Object } r && r.GetProperty("recommendationId").GetString() == recommendation);
    }

    [Fact]
    public async Task A_reopened_conversation_shows_the_order_and_its_status_now_instead_of_an_open_recommendation()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();
        var before = await SavedAnswerAsync(w, recommendation);
        Assert.Equal(JsonValueKind.Null, before.GetProperty("run").GetProperty("submittedOrder").ValueKind);
        Assert.Contains("Nothing is ordered until you submit it", before.GetProperty("content").GetString());

        var order = await w.SubmitAsync(recommendation);

        var after = await SavedAnswerAsync(w, recommendation);
        var run = after.GetProperty("run");
        Assert.Equal((Id(order), "PO-000001", "PendingApproval"), (run.GetProperty("submittedOrder").GetProperty("id").GetInt32(), run.GetProperty("submittedOrder").GetProperty("orderNumber").GetString(), run.GetProperty("submittedOrder").GetProperty("status").GetString()));
        Assert.True(run.GetProperty("purchaseOrderCreated").GetBoolean());
        Assert.Contains("submitted as PO-000001", run.GetProperty("notice").GetString());
        Assert.DoesNotContain("Nothing is ordered", after.GetProperty("content").GetString());

        await w.DoAsync(w.Approver, order, "approve");
        Assert.Equal("Approved", (await SavedAnswerAsync(w, recommendation)).GetProperty("run").GetProperty("submittedOrder").GetProperty("status").GetString());
        Assert.DoesNotContain("PO-000001", await w.DbAsync(db => db.ChatMessages.Where(m => m.RunResponseJson != null).Select(m => m.RunResponseJson!).SingleAsync())); // the saved row is history
    }

    [Fact]
    public async Task A_message_saved_with_the_earlier_wording_does_not_claim_that_there_is_no_order()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();
        w.Sql("UPDATE ChatMessages SET Content = 'I recommend paper. This is a recommendation only; no order has been created.' WHERE Role = 'Assistant'");
        await w.SubmitAsync(recommendation);

        Assert.Equal("I recommend paper.", (await SavedAnswerAsync(w, recommendation)).GetProperty("content").GetString());
    }
}
