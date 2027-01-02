using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Orders;
using Procurement.AuditLedgerWriter;
using Procurement.Core.Domain.Enums;
using Procurement.Identity;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

/// <summary>Attempts to get something approved or executed that should not be, each with what must happen instead. All checks are on the server.</summary>
public sealed class OrderSecurityTests
{
    // ---------- authority and separation of duties ----------

    [Fact]
    public async Task An_approver_cannot_go_above_the_own_limit()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        using var junior = await w.App.SignedInAsync(HumanRoles.Approver, "junior@example.test", ("Manufacturing", CostCentre, 100));

        Refused(await w.ActAsync(junior, order, "approve"), HttpStatusCode.Forbidden, "OUTSIDE_AUTHORITY");
        Refused(await w.ActAsync(junior, order, "reject", "no"), HttpStatusCode.Forbidden, "OUTSIDE_AUTHORITY");

        Assert.Empty((await junior.GetAsync("/api/orders?status=PendingApproval")).Json.GetProperty("orders").EnumerateArray());
        await AssertUndecidedAsync(w, order);
    }

    [Fact]
    public async Task An_approver_of_another_cost_centre_cannot_see_or_decide_the_order()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        using var other = await w.App.SignedInAsync(HumanRoles.Approver, "other@example.test", ("Maintenance", "MNT-001", 1_000_000));

        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/orders/{Id(order)}")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await other.GetAsync($"/api/orders/{Id(order)}/evidence")).Status); // for the Auditor only
        Refused(await w.ActAsync(other, order, "approve"), HttpStatusCode.NotFound, "ORDER_NOT_FOUND");
        Assert.Empty((await other.GetAsync("/api/orders")).Json.GetProperty("orders").EnumerateArray());
        await AssertUndecidedAsync(w, order);
    }

    [Fact]
    public async Task Nobody_approves_the_own_order_even_after_becoming_an_approver()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        await w.App.OperateAsync("requester@example.test", async (accounts, user) =>
        {
            await accounts.SetRoleAsync(user, HumanRoles.Approver);
            await accounts.GrantAsync(user, "Manufacturing", AccessGrant.Any, 1_000_000);
        });
        Assert.Equal("Full", await w.Requester.SignInAsync("requester@example.test"));

        Refused(await w.ActAsync(w.Requester, order, "approve"), HttpStatusCode.Forbidden, "OUTSIDE_AUTHORITY");

        await AssertUndecidedAsync(w, order);
    }

    [Fact]
    public async Task One_requester_cannot_reach_what_belongs_to_another()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();
        var order = await w.SubmitAsync(await w.RecommendAsync());
        using var stranger = await w.App.SignedInAsync(HumanRoles.Requester, "stranger@example.test", ("Manufacturing", CostCentre, null));

        Refused(await stranger.PostAsync("/api/orders", new { recommendationId = recommendation, purpose = "mine now" }), HttpStatusCode.NotFound, "RECOMMENDATION_NOT_FOUND");
        Assert.Equal(HttpStatusCode.NotFound, (await stranger.GetAsync($"/api/orders/{Id(order)}")).Status);
        foreach (var action in new[] { "execute", "cancel", "evaluate" })
        {
            Refused(await w.ActAsync(stranger, order, action), HttpStatusCode.NotFound, "ORDER_NOT_FOUND");
        }

        Assert.Empty((await stranger.GetAsync("/api/recommendations")).Json.EnumerateArray());
        Assert.Empty((await stranger.GetAsync("/api/orders")).Json.GetProperty("orders").EnumerateArray());
        Assert.Equal("PendingApproval", Status(await w.ReadAsync(w.Requester, order)));
    }

    [Fact]
    public async Task The_Administrator_sees_progress_but_no_contents_and_can_do_nothing()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        using var admin = await w.App.SignedInAsync(HumanRoles.Administrator, "admin@example.test");

        var list = (await admin.GetAsync("/api/orders")).Json.GetProperty("orders");
        var row = Assert.Single(list.EnumerateArray());
        Assert.Empty(row.GetProperty("actions").EnumerateArray());
        var seen = await w.ReadAsync(admin, order);
        var text = seen.ToString() + list;
        Assert.DoesNotContain("A4", text);
        Assert.DoesNotContain("Office supplies for the quarter", text);
        Assert.DoesNotContain(order.GetProperty("summary").GetProperty("supplierName").GetString()!, text);
        Assert.DoesNotContain(order.GetProperty("summary").GetProperty("snapshotHash").GetString()!, text);
        Assert.Empty((await admin.GetAsync("/api/orders?search=A4")).Json.GetProperty("orders").EnumerateArray()); // nor by searching
        foreach (var action in new[] { "approve", "reject", "execute", "cancel", "evaluate", "review" })
        {
            Assert.Equal(HttpStatusCode.Forbidden, (await w.ActAsync(admin, order, action, "because")).Status);
        }

        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync($"/api/orders/{Id(order)}/evidence")).Status);
        await AssertUndecidedAsync(w, order);
    }

    [Theory]
    [InlineData("approve")]
    [InlineData("reject")]
    public async Task Requester_and_Auditor_cannot_decide(string action)
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();

        Assert.Equal(HttpStatusCode.Forbidden, (await w.ActAsync(w.Requester, order, action, "please")).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await w.ActAsync(w.Auditor, order, action, "please")).Status);

        await AssertUndecidedAsync(w, order);
    }

    [Fact]
    public async Task A_change_without_the_csrf_token_is_refused()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        w.Approver.Csrf = "forged";

        var (status, _) = await w.ActAsync(w.Approver, order, "approve");

        Assert.Equal(HttpStatusCode.BadRequest, status);
        await AssertUndecidedAsync(w, order);
    }

    // ---------- replay, duplicates, concurrency ----------

    [Fact]
    public async Task A_decision_cannot_be_made_twice_or_replayed()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        await w.DoAsync(w.Approver, order, "approve");

        Refused(await w.ActAsync(w.Approver, order, "approve"), HttpStatusCode.Conflict, "ALREADY_DECIDED");
        Refused(await w.ActAsync(w.Approver, order, "reject", "changed my mind"), HttpStatusCode.Conflict, "ALREADY_DECIDED");

        Assert.Equal(1, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
        Assert.Equal(1, await w.DbAsync(db => db.BudgetCommitments.CountAsync(c => c.OrderId != null)));
    }

    [Fact]
    public async Task Approvals_at_the_same_moment_approve_once()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        using var second = await w.App.SignedInAsync(HumanRoles.Approver, "second@example.test", ("Manufacturing", CostCentre, 1_000_000));

        var answers = await Task.WhenAll(
            w.ActAsync(w.Approver, order, "approve"), w.ActAsync(second, order, "approve"),
            w.ActAsync(w.Approver, order, "approve"), w.ActAsync(second, order, "reject", "too many"));

        Assert.Single(answers, a => a.Status == HttpStatusCode.OK);
        Assert.All(answers.Where(a => a.Status != HttpStatusCode.OK), a => Assert.Equal("ALREADY_DECIDED", a.Json.GetProperty("code").GetString()));
        Assert.Equal(1, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
        Assert.True(await w.DbAsync(db => db.BudgetCommitments.CountAsync(c => c.OrderId != null)) <= 1);
    }

    [Fact]
    public async Task Executions_at_the_same_moment_execute_once()
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");

        var answers = await Task.WhenAll(w.ActAsync(w.Requester, approved, "execute"), w.ActAsync(w.Requester, approved, "execute"), w.ActAsync(w.Requester, approved, "execute"));

        Assert.Single(answers, a => a.Status == HttpStatusCode.OK);
        Assert.Equal(1, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
    }

    [Fact]
    public async Task Submitting_one_recommendation_again_gives_the_same_order()
    {
        using var w = await OrderWorld.StartAsync();
        var recommendation = await w.RecommendAsync();

        var all = await Task.WhenAll(w.SubmitAsync(recommendation), w.SubmitAsync(recommendation), w.SubmitAsync(recommendation));

        Assert.Single(all.Select(Id).Distinct());
        Assert.Equal(1, await w.DbAsync(db => db.Orders.CountAsync()));
    }

    [Fact]
    public async Task A_decision_on_something_else_than_what_was_seen_is_refused()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        var version = order.GetProperty("summary").GetProperty("version").GetInt32();
        var hash = order.GetProperty("summary").GetProperty("snapshotHash").GetString();

        Refused(await w.Approver.PostAsync($"/api/orders/{Id(order)}/approve", new { version, snapshotHash = new string('0', 64) }), HttpStatusCode.Conflict, "STALE_ORDER");
        Refused(await w.Approver.PostAsync($"/api/orders/{Id(order)}/approve", new { version = version + 1, snapshotHash = hash }), HttpStatusCode.Conflict, "STALE_ORDER");
        Refused(await w.Approver.PostAsync($"/api/orders/{Id(order)}/approve", new { }), HttpStatusCode.Conflict, "STALE_ORDER");

        await AssertUndecidedAsync(w, order);
    }

    // ---------- the order changes after governance saw it ----------

    [Fact]
    public async Task An_order_changed_in_the_database_is_not_approved()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        w.Sql($"UPDATE Orders SET SupplierName = 'Somebody Else Ltd' WHERE Id = {Id(order)}");

        Refused(await w.ActAsync(w.Approver, order, "approve"), HttpStatusCode.Conflict, "ORDER_INTEGRITY_FAILED");

        await AssertUndecidedAsync(w, order);
        Assert.Contains(await w.App.EventsAsync("approver@example.test"), e => e.StartsWith("OrderSecurityFailure", StringComparison.Ordinal));
        Assert.Equal("NotVerified", (await w.EvidenceAsync(order)).GetProperty("overall").GetString());
    }

    [Fact]
    public async Task Rewriting_the_order_together_with_its_hash_does_not_get_it_approved()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        // An attacker with the database who also recomputes the hash. The ledger still holds what governance cleared.
        var forged = await w.DbAsync(async db =>
        {
            var stored = await db.Orders.Include(o => o.Lines).SingleAsync(o => o.Id == Id(order));
            stored.SupplierName = "Somebody Else Ltd";
            return OrderSnapshot.Hash(stored);
        });
        w.Sql($"UPDATE Orders SET SupplierName = 'Somebody Else Ltd', ContentHash = '{forged}' WHERE Id = {Id(order)}");
        var seen = await w.ReadAsync(w.Approver, order);

        Refused(await w.ActAsync(w.Approver, seen, "approve"), HttpStatusCode.Conflict, "EVIDENCE_MISMATCH");

        await AssertUndecidedAsync(w, order);
        Assert.Equal("Altered", (await w.EvidenceAsync(order)).GetProperty("queueBinding").GetString());
    }

    [Fact]
    public async Task A_quantity_changed_after_approval_is_not_executed()
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");
        w.Sql($"UPDATE OrderLines SET Quantity = 500 WHERE OrderId = {Id(approved)}");

        await w.RefusedToRequesterAsync(await w.ActAsync(w.Requester, approved, "execute"), approved, HttpStatusCode.Conflict, "ORDER_INTEGRITY_FAILED");

        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
    }

    [Fact]
    public async Task A_status_set_to_Approved_by_hand_is_not_executed()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        w.Sql($"UPDATE Orders SET Status = 'Approved' WHERE Id = {Id(order)}");

        await w.RefusedToRequesterAsync(await w.ActAsync(w.Requester, order, "execute"), order, HttpStatusCode.Conflict, "APPROVAL_INVALID");

        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
    }

    [Fact]
    public async Task An_approval_with_a_changed_signature_or_approver_is_not_executed()
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");
        w.Sql($"UPDATE ApprovalRecords SET ApproverUserId = 'someone-else' WHERE OrderId = {Id(approved)}");

        await w.RefusedToRequesterAsync(await w.ActAsync(w.Requester, approved, "execute"), approved, HttpStatusCode.Conflict, "APPROVAL_INVALID");

        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
        var evidence = await w.EvidenceAsync(approved);
        Assert.Equal("Altered", evidence.GetProperty("approvals")[0].GetProperty("signature").GetString());
        Assert.Equal("NotVerified", evidence.GetProperty("overall").GetString());
    }

    [Fact]
    public async Task An_approval_cannot_be_moved_to_another_order()
    {
        using var w = await OrderWorld.StartAsync();
        var first = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");
        var second = await w.SubmitAsync();
        // The signed approval of the first order is copied onto the second, identical in product and price.
        w.Sql($"""
            INSERT INTO ApprovalRecords (OrderId, OrderVersion, DemoRoleId, Decision, Comment, ContentHash, DecidedAtUtc, IsSuperseded, ApproverUserId, ApproverRole, AuthorityDepartment,
                AuthorityCostCentre, AuthorityLimitCents, GovernanceDecisionId, SignedPayload, Signature, SigningKeyId, Level)
            SELECT {Id(second)}, OrderVersion, DemoRoleId, Decision, Comment, ContentHash, DecidedAtUtc, IsSuperseded, ApproverUserId, ApproverRole, AuthorityDepartment,
                AuthorityCostCentre, AuthorityLimitCents, GovernanceDecisionId, SignedPayload, Signature, SigningKeyId, Level FROM ApprovalRecords WHERE OrderId = {Id(first)}
            """);
        w.Sql($"UPDATE Orders SET Status = 'Approved' WHERE Id = {Id(second)}");

        await w.RefusedToRequesterAsync(await w.ActAsync(w.Requester, second, "execute"), second, HttpStatusCode.Conflict, "APPROVAL_INVALID");

        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
    }

    [Fact]
    public async Task A_price_change_before_approval_sends_the_order_back()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        await w.ChangeAsync(async db => (await db.Products.FirstAsync(p => db.OrderLines.Any(l => l.OrderId == Id(order) && l.ProductId == p.Id))).UnitPriceCents += 100);

        Refused(await w.ActAsync(w.Approver, order, "approve"), HttpStatusCode.Conflict, "CATALOGUE_CHANGED");

        Assert.Equal("GovernanceDenied", Status(await w.ReadAsync(w.Requester, order)));
        Assert.Equal(0, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
    }

    [Fact]
    public async Task A_price_change_after_approval_withdraws_the_approval_and_frees_the_budget()
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");
        await w.ChangeAsync(async db => (await db.Products.FirstAsync(p => db.OrderLines.Any(l => l.OrderId == Id(approved) && l.ProductId == p.Id))).UnitPriceCents += 100);

        Refused(await w.ActAsync(w.Requester, approved, "execute"), HttpStatusCode.Conflict, "CATALOGUE_CHANGED");

        Assert.True(await w.DbAsync(db => db.ApprovalRecords.AllAsync(a => a.IsSuperseded)));
        Assert.Equal(BudgetCommitmentStatus.Released, (await w.DbAsync(db => db.BudgetCommitments.AsNoTracking().SingleAsync(c => c.OrderId != null))).Status);
        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
    }

    [Fact]
    public async Task A_budget_that_is_gone_by_the_time_of_approval_stops_it()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        await w.ChangeAsync(async db => (await db.BudgetAllocations.SingleAsync(a => a.CostCentreCode == CostCentre)).AllocatedCents = 3_000_100);

        Refused(await w.ActAsync(w.Approver, order, "approve"), HttpStatusCode.Conflict, "GOVERNANCE_DENIED");

        Assert.Equal("GovernanceDenied", Status(await w.ReadAsync(w.Requester, order)));
        Assert.Equal(0, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
    }

    // ---------- the evidence ledger is damaged ----------

    [Theory]
    [InlineData("changed", "LEDGER_INVALID")]
    [InlineData("cut", "LEDGER_TRUNCATED")]
    [InlineData("removed", "LEDGER_MISSING")]
    [InlineData("no-checkpoint", "CHECKPOINT_MISSING")]
    [InlineData("forged-checkpoint", "CHECKPOINT_INVALID")]
    [InlineData("half-line", "LEDGER_INVALID")]
    public async Task With_a_damaged_ledger_nothing_protected_happens(string damage, string problem)
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");
        var waiting = await w.SubmitAsync();
        var lines = File.ReadAllLines(w.LedgerPath);
        switch (damage)
        {
            case "changed": File.WriteAllText(w.LedgerPath, File.ReadAllText(w.LedgerPath).Replace("\"Approved\"", "\"Rejected\"", StringComparison.Ordinal)); break;
            case "cut": File.WriteAllText(w.LedgerPath, string.Concat(lines[..^2].Select(l => l + "\n"))); break;
            case "removed": File.Delete(w.LedgerPath); break;
            case "no-checkpoint": File.Delete(w.CheckpointPath); break;
            case "forged-checkpoint": File.WriteAllText(w.CheckpointPath, System.Text.RegularExpressions.Regex.Replace(File.ReadAllText(w.CheckpointPath), "\"sequence\":[0-9]+", "\"sequence\":1")); break;
            case "half-line": File.AppendAllText(w.LedgerPath, "{\"entry_id\":"); break;
        }

        var before = File.Exists(w.LedgerPath) ? File.ReadAllText(w.LedgerPath) : null;

        var execute = await w.ActAsync(w.Requester, approved, "execute");
        var approve = await w.ActAsync(w.Approver, waiting, "approve");
        var cancel = await w.ActAsync(w.Requester, waiting, "cancel");

        Refused(execute, HttpStatusCode.ServiceUnavailable, "CANNOT_COMPLETE"); // the requester is not told what is wrong with the evidence
        Refused(approve, HttpStatusCode.ServiceUnavailable, "EVIDENCE_UNAVAILABLE");
        Refused(cancel, HttpStatusCode.ServiceUnavailable, "CANNOT_COMPLETE");
        Assert.Equal(before, File.Exists(w.LedgerPath) ? File.ReadAllText(w.LedgerPath) : null); // nothing is written onto a ledger that cannot be trusted
        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
        Assert.Equal(1, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
        Assert.Equal(OrderStatus.PendingApproval, await w.DbAsync(db => db.Orders.Where(o => o.Id == Id(waiting)).Select(o => o.Status).SingleAsync()));
        Assert.Contains(await w.App.EventsAsync("approver@example.test"), e => e.StartsWith("EvidenceLedgerFailure", StringComparison.Ordinal));
        var evidence = await w.EvidenceAsync(approved);
        Assert.False(evidence.GetProperty("ledger").GetProperty("sound").GetBoolean());
        Assert.Equal(problem, evidence.GetProperty("ledger").GetProperty("problem").GetString());
        Assert.Equal("NotVerified", evidence.GetProperty("overall").GetString());
        Assert.All(evidence.GetProperty("events").EnumerateArray(), e => Assert.Equal("LedgerUnavailable", e.GetProperty("integrity").GetString()));
        // Errors say what happened and nothing about the machine.
        Assert.All(new[] { execute, approve, cancel }, a => Assert.DoesNotContain(w.App.Folder, a.Json.ToString()));
    }

    [Fact]
    public async Task A_changed_or_removed_event_row_shows_in_the_evidence()
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");
        w.Sql("UPDATE AuditEvents SET Summary = 'Nothing to see' WHERE EventType = 'OrderSubmitted'");
        w.Sql("DELETE FROM AuditEvents WHERE EventType = 'OrderApproved'");

        var evidence = await w.EvidenceAsync(approved);

        Assert.Equal("NotVerified", evidence.GetProperty("overall").GetString());
        Assert.Contains(evidence.GetProperty("events").EnumerateArray(), e => e.GetProperty("integrity").GetString() == "Altered");
        Assert.Contains("OrderApproved", evidence.GetProperty("ledgerOnlyEntries").ToString());
        var report = (await w.Auditor.GetAsync("/api/audit/compliance-report")).Json;
        Assert.NotEmpty(report.GetProperty("policyExceptions").EnumerateArray());
    }

    [Fact]
    public async Task Answers_and_logs_carry_no_keys_tokens_or_passwords()
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");
        await w.DoAsync(w.Requester, approved, "execute");
        await w.EvidenceAsync(approved);

        var everything = string.Join("\n", w.App.Logs) + string.Join("\n", w.Requester.Received.Concat(w.Approver.Received).Concat(w.Auditor.Received));
        Assert.DoesNotContain("PRIVATE KEY", everything);
        Assert.All(w.App.Passwords.Values, p => Assert.DoesNotContain(p, everything));
        Assert.All(Directory.GetFiles(Path.Combine(w.App.Folder, "procurement.order-keys")), f => Assert.DoesNotContain("PRIVATE KEY", File.ReadAllText(f)));
    }

    // ---------- the signing key is damaged or lost ----------

    [Fact]
    public async Task A_key_that_cannot_be_read_stops_every_change_and_moving_it_aside_recovers()
    {
        using var w = await OrderWorld.StartAsync();
        var approved = await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve");
        var waiting = await w.SubmitAsync();
        var keyFile = Path.Combine(w.App.Folder, "procurement.order-keys", "signing.key");
        File.WriteAllBytes(keyFile, [1, 2, 3, 4]);
        Forget(w);
        var ledger = File.ReadAllText(w.LedgerPath);

        Refused(await w.ActAsync(w.Requester, approved, "execute"), HttpStatusCode.ServiceUnavailable, "CANNOT_COMPLETE");
        Refused(await w.ActAsync(w.Approver, waiting, "approve"), HttpStatusCode.ServiceUnavailable, "SIGNING_UNAVAILABLE");

        Assert.Equal(ledger, File.ReadAllText(w.LedgerPath));
        Assert.Equal(0, await w.DbAsync(db => db.SimulatedExecutions.CountAsync()));
        Assert.Equal(1, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
        Assert.Equal([1, 2, 3, 4], File.ReadAllBytes(keyFile)); // never silently replaced

        // The documented recovery: a person moves the key aside. A new one is made; the public keys of the old one still check what it signed.
        File.Move(keyFile, keyFile + ".unreadable");
        Forget(w);
        Assert.Equal("Executed", Status(await w.DoAsync(w.Requester, approved, "execute")));
        Assert.Equal("Verified", (await w.EvidenceAsync(approved)).GetProperty("overall").GetString());
    }

    /// <summary>What a restart does: the key held in memory is dropped.</summary>
    private static void Forget(OrderWorld w) => ((OrderSigningKeys)w.App.Services.GetRequiredService<IOrderSigner>()).Dispose();

    private static async Task AssertUndecidedAsync(OrderWorld w, JsonElement order)
    {
        Assert.Equal(0, await w.DbAsync(db => db.ApprovalRecords.CountAsync()));
        Assert.Equal(0, await w.DbAsync(db => db.BudgetCommitments.CountAsync(c => c.OrderId != null)));
        Assert.Equal(OrderStatus.PendingApproval, await w.DbAsync(db => db.Orders.Where(o => o.Id == Id(order)).Select(o => o.Status).SingleAsync()));
    }
}
