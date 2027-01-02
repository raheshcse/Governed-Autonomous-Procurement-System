using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Procurement.Identity;
using static Procurement.Api.Tests.Orders.OrderWorld;

namespace Procurement.Api.Tests.Orders;

/// <summary>The Auditor's investigation of ledger events: overview, filters, order and the detail of one event. See also <see cref="LedgerEventsTests"/>.</summary>
public sealed class LedgerInvestigationTests
{
    private const string Path = "/api/audit/ledger-events";

    private static async Task<JsonElement> ReadAsync(OrderWorld w, string query = "")
    {
        var (status, json) = await w.Auditor.GetAsync(Path + query);
        Assert.True(status == HttpStatusCode.OK, $"{(int)status} {json}");
        return json;
    }

    private static List<JsonElement> Events(JsonElement page) => page.GetProperty("events").EnumerateArray().ToList();

    private static string? Text(JsonElement e, string name) => e.GetProperty(name).GetString();

    private static async Task<JsonElement> DetailAsync(OrderWorld w, string eventType)
    {
        var only = Events(await ReadAsync(w, "?eventType=" + eventType))[0];
        return await ReadAsync(w, "/" + only.GetProperty("sequence").GetInt32());
    }

    private static async Task<OrderWorld> WithAnApprovedOrderAsync()
    {
        var w = await OrderWorld.StartAsync();
        await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve", "Within plan");
        return w;
    }

    [Fact]
    public async Task The_overview_counts_the_real_events_whatever_the_filter()
    {
        using var w = await WithAnApprovedOrderAsync();
        var stored = await w.DbAsync(db => db.AuditEvents.CountAsync(e => e.EventId != null));

        var all = (await ReadAsync(w)).GetProperty("summary");
        var filtered = await ReadAsync(w, "?eventType=OrderApproved");

        Assert.Equal(stored, all.GetProperty("ledgerEvents").GetInt32());
        Assert.Equal(stored, all.GetProperty("verified").GetInt32());
        Assert.Equal((0, 0, 0, 1), (all.GetProperty("altered").GetInt32(), all.GetProperty("unconfirmed").GetInt32(), all.GetProperty("unavailable").GetInt32(), all.GetProperty("relatedOrders").GetInt32()));
        Assert.Contains("OrderApproved", all.GetProperty("eventTypes").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(all.ToString(), filtered.GetProperty("summary").ToString());
        Assert.Equal(1, filtered.GetProperty("matchingEvents").GetInt32());
    }

    [Fact]
    public async Task A_complete_and_untouched_lifecycle_has_no_altered_or_unknown_event()
    {
        using var w = await OrderWorld.StartAsync();
        await w.DoAsync(w.Requester, await w.DoAsync(w.Approver, await w.SubmitAsync(), "approve"), "execute");
        await w.DoAsync(w.Approver, await w.SubmitAsync(), "reject", "Not needed");
        await w.DoAsync(w.Requester, await w.SubmitAsync(), "cancel");

        var page = await ReadAsync(w, "?take=100");

        Assert.All(Events(page), e => Assert.Equal("Verified", Text(e, "evidenceState")));
        Assert.DoesNotContain("Unknown", page.GetProperty("summary").GetProperty("eventTypes").EnumerateArray().Select(x => x.GetString()));
        Assert.Contains("ApprovalVerified", page.GetProperty("summary").GetProperty("eventTypes").EnumerateArray().Select(x => x.GetString()));
        Assert.Equal(await w.DbAsync(db => db.AuditEvents.CountAsync(e => e.EventId != null)), page.GetProperty("summary").GetProperty("verified").GetInt32());
    }

    [Theory]
    [InlineData("actor=Approver", "actor", "Approver")]
    [InlineData("actor=system", "actor", "System")]
    [InlineData("outcome=Allowed", "outcome", "Allowed")]
    [InlineData("evidence=Verified", "evidenceState", "Verified")]
    [InlineData("orderNumber=po-000001", "orderNumber", "PO-000001")]
    public async Task Every_filter_is_applied_by_the_server(string query, string field, string expected)
    {
        using var w = await WithAnApprovedOrderAsync();

        var events = Events(await ReadAsync(w, "?" + query));

        Assert.NotEmpty(events);
        Assert.All(events, e => Assert.Equal(expected, Text(e, field)));
        Assert.Empty(Events(await ReadAsync(w, "?orderNumber=PO-999999&" + query.Replace("orderNumber=po-000001", "actor=System", StringComparison.Ordinal))));
    }

    [Fact]
    public async Task The_date_range_includes_its_start_and_excludes_its_end()
    {
        using var w = await WithAnApprovedOrderAsync();
        var times = Events(await ReadAsync(w)).Select(e => e.GetProperty("occurredAtUtc").GetDateTimeOffset()).Order().ToList();
        static string At(DateTimeOffset t) => Uri.EscapeDataString(t.ToString("O"));

        Assert.Equal(times.Count, Events(await ReadAsync(w, $"?from={At(times[0])}&to={At(times[^1].AddTicks(1))}")).Count);
        Assert.Equal(times.Count(t => t < times[^1]), Events(await ReadAsync(w, $"?to={At(times[^1])}")).Count);
        Assert.Empty(Events(await ReadAsync(w, $"?from={At(times[^1].AddSeconds(1))}")));
    }

    [Theory]
    [InlineData("newest", "before", "nextBeforeSequence")]
    [InlineData("oldest", "after", "nextAfterSequence")]
    public async Task Pages_in_both_orders_show_every_event_once(string sort, string cursor, string next)
    {
        using var w = await WithAnApprovedOrderAsync();
        var seen = new List<int>();
        for (var position = string.Empty; ;)
        {
            var page = await ReadAsync(w, $"?take=3&sort={sort}{position}");
            var events = Events(page);
            Assert.InRange(events.Count, 1, 3);
            seen.AddRange(events.Select(e => e.GetProperty("sequence").GetInt32()));
            if (page.GetProperty(next).ValueKind == JsonValueKind.Null)
            {
                break;
            }

            position = $"&{cursor}={page.GetProperty(next).GetInt32()}";
        }

        var expected = Enumerable.Range(0, await w.DbAsync(db => db.AuditEvents.CountAsync(e => e.EventId != null)));
        Assert.Equal(sort == "oldest" ? expected : expected.Reverse(), seen);
    }

    [Theory]
    [InlineData("?sort=sideways")]
    [InlineData("?evidence=Fine")]
    [InlineData("?from=yesterday")]
    [InlineData("?take=101")]
    [InlineData("/-1")]
    public async Task Unusable_questions_are_rejected(string query)
    {
        using var w = await OrderWorld.StartAsync();
        Assert.Contains(await w.Auditor.StatusAsync(Path + query), new[] { HttpStatusCode.BadRequest, HttpStatusCode.NotFound });
    }

    [Fact]
    public async Task The_detail_of_a_governance_event_explains_the_evaluation()
    {
        using var w = await WithAnApprovedOrderAsync();

        var detail = await DetailAsync(w, "GovernanceEvaluationCompleted"); // the newest: at approval

        var governance = detail.GetProperty("governance");
        Assert.Equal("Recorded", Text(governance, "register"));
        Assert.Equal("Allowed", Text(governance, "outcome"));
        Assert.True(governance.GetProperty("outcomeMatchesRegister").GetBoolean());
        Assert.Equal("Procurement Governance Specification", Text(governance, "specificationName"));
        Assert.Equal("1.1.0", Text(governance, "specificationVersion"));
        Assert.Equal("approval", Text(governance, "stage"));
        Assert.Equal(["INV-01", "INV-02", "INV-03", "INV-04", "PRE-01", "PRE-02"], governance.GetProperty("conditions").EnumerateArray().Select(c => Text(c, "code")).Order());
        Assert.True(governance.GetProperty("conditions").EnumerateArray().Single(c => Text(c, "code") == "PRE-01").GetProperty("gamma").GetDouble() > 1.10);
    }

    [Fact]
    public async Task The_detail_of_an_approval_shows_who_decided_and_checks_the_signature()
    {
        using var w = await WithAnApprovedOrderAsync();

        var detail = await DetailAsync(w, "OrderApproved");

        var information = detail.GetProperty("information");
        Assert.Equal(("approver@example.test", "Approver", "HumanApproval"), (Text(information, "actor"), Text(information, "actorRole"), Text(information, "category")));
        Assert.Contains("Within plan", Text(information, "summary"));
        var integrity = detail.GetProperty("integrity");
        Assert.Equal(Text(integrity, "recordHash"), Text(integrity, "currentRecordHash"));
        Assert.Empty(integrity.GetProperty("differences").EnumerateArray());
        Assert.Equal("NotSigned", Text(integrity, "entrySignature")); // said plainly: an entry has no signature of its own
        Assert.Equal("Verified", Text(integrity.GetProperty("checkpoint"), "state"));
        Assert.True(integrity.GetProperty("coveredByCheckpoint").GetBoolean());
        Assert.Equal(("Verified", "ECDSA P-256 with SHA-256"), (Text(integrity.GetProperty("decision"), "state"), Text(integrity.GetProperty("decision"), "algorithm")));
        Assert.Equal(64, Text(integrity.GetProperty("decision"), "keyId")!.Length);

        var sequence = detail.GetProperty("event").GetProperty("sequence").GetInt32();
        var before = await ReadAsync(w, "/" + (sequence - 1));
        Assert.Equal(Text(before.GetProperty("integrity"), "entryHash"), Text(integrity, "previousEntryHash"));

        w.Sql("UPDATE ApprovalRecords SET Comment = 'something else'");
        Assert.Equal("Altered", Text((await DetailAsync(w, "OrderApproved")).GetProperty("integrity").GetProperty("decision"), "state"));
    }

    [Theory]
    [InlineData("Outcome = 'Denied'", "outcome")]
    [InlineData("ActorRole = 'Auditor'", "actor role")]
    [InlineData("Summary = 'rewritten'", "summary, details, category or actor type")]
    public async Task An_altered_event_says_what_differs_and_keeps_what_the_ledger_recorded(string change, string expected)
    {
        using var w = await WithAnApprovedOrderAsync();
        w.Sql($"UPDATE AuditEvents SET {change} WHERE EventType = 'OrderApproved'");

        var page = await ReadAsync(w, "?evidence=Altered");
        var detail = await DetailAsync(w, "OrderApproved");

        Assert.Equal(1, page.GetProperty("summary").GetProperty("altered").GetInt32());
        Assert.Equal(JsonValueKind.Null, Assert.Single(Events(page)).GetProperty("outcome").ValueKind);
        Assert.Equal([expected], detail.GetProperty("integrity").GetProperty("differences").EnumerateArray().Select(d => d.GetString()));
        Assert.NotEqual(Text(detail.GetProperty("integrity"), "recordHash"), Text(detail.GetProperty("integrity"), "currentRecordHash"));
        Assert.Equal("Approved", Text(detail.GetProperty("recorded"), "outcome"));
    }

    [Fact]
    public async Task Conditions_from_an_altered_evaluation_are_not_shown()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        w.Sql("UPDATE AuditEvents SET DetailsJson = replace(DetailsJson, '\"Cleared\":true', '\"Cleared\":false') WHERE EventType = 'GovernanceEvaluationCompleted'");

        var governance = (await DetailAsync(w, "EnteredApprovalQueue")).GetProperty("governance");

        Assert.Equal("Altered", Text(governance, "conditionsEvidence"));
        Assert.Empty(governance.GetProperty("conditions").EnumerateArray());
        Assert.Equal("Allowed", Text(governance, "outcome")); // from the register, which is a separate file
    }

    [Fact]
    public async Task A_removed_row_is_unconfirmed_and_its_entry_stays_visible()
    {
        using var w = await WithAnApprovedOrderAsync();
        w.Sql("DELETE FROM AuditEvents WHERE EventType = 'ApprovalReviewStarted' OR EventType = 'OrderApproved'");

        var summary = (await ReadAsync(w)).GetProperty("summary");
        var detail = await DetailAsync(w, "OrderApproved");

        Assert.Equal(1, summary.GetProperty("unconfirmed").GetInt32());
        Assert.Equal("Unconfirmed", Text(detail.GetProperty("event"), "evidenceState"));
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("information").ValueKind);
        Assert.Equal("Approved", Text(detail.GetProperty("recorded"), "outcome"));
        Assert.Equal("Unavailable", Text(detail.GetProperty("integrity").GetProperty("decision"), "state"));
    }

    [Fact]
    public async Task A_row_without_its_ledger_entry_is_counted_as_unavailable()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        w.Sql("INSERT INTO AuditEvents (EventId, OccurredAtUtc, EventType, Category, ActorType, ActorId, OrderId, Outcome, Summary) "
            + "SELECT '11111111-1111-1111-1111-111111111111', OccurredAtUtc, 'OrderApproved', Category, ActorType, ActorId, OrderId, 'Approved', 'invented' FROM AuditEvents WHERE EventType = 'OrderCreated'");

        var page = await ReadAsync(w);

        Assert.Equal("Verified", Text(page, "ledgerState"));
        Assert.Equal(1, page.GetProperty("summary").GetProperty("unavailable").GetInt32());
        Assert.Equal("OrderApproved", Text(Assert.Single(page.GetProperty("summary").GetProperty("unavailableEvents").EnumerateArray()), "eventType"));
        Assert.DoesNotContain(Events(page), e => Text(e, "eventType") == "OrderApproved");
    }

    [Fact]
    public async Task With_a_damaged_ledger_no_number_and_no_detail_looks_verified()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        var rows = await w.DbAsync(db => db.AuditEvents.CountAsync(e => e.EventId != null));
        File.WriteAllText(w.LedgerPath, File.ReadAllText(w.LedgerPath).Replace("\"OrderCreated\"", "\"OrderAltered\"", StringComparison.Ordinal));

        var summary = (await ReadAsync(w)).GetProperty("summary");
        var detail = await ReadAsync(w, "/0");

        Assert.All(new[] { "ledgerEvents", "verified", "altered", "unconfirmed" }, n => Assert.Equal(JsonValueKind.Null, summary.GetProperty(n).ValueKind));
        Assert.Equal(rows, summary.GetProperty("unavailable").GetInt32());
        Assert.Equal("Altered", Text(detail, "ledgerState"));
        Assert.All(new[] { "event", "integrity", "governance", "information", "recorded" }, n => Assert.Equal(JsonValueKind.Null, detail.GetProperty(n).ValueKind));
    }

    [Fact]
    public async Task An_event_outside_the_scope_is_not_found_and_not_counted()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        using var limited = await w.App.SignedInAsync(HumanRoles.Auditor, "limited@example.test", ("Maintenance", "MNT-001", null));

        Assert.Equal(HttpStatusCode.NotFound, await limited.StatusAsync(Path + "/0"));
        Assert.Equal(HttpStatusCode.NotFound, await w.Auditor.StatusAsync(Path + "/9999"));
        var summary = (await limited.GetAsync(Path)).Json.GetProperty("summary");
        Assert.Equal((0, 0), (summary.GetProperty("ledgerEvents").GetInt32(), summary.GetProperty("relatedOrders").GetInt32()));
    }

    [Theory]
    [InlineData(HumanRoles.Requester)]
    [InlineData(HumanRoles.Approver)]
    [InlineData(HumanRoles.Administrator)]
    public async Task Nobody_but_the_Auditor_reaches_an_event_and_nobody_can_change_one(string role)
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        using var other = await w.App.SignedInAsync(role, "other-" + role.ToLowerInvariant() + "@example.test");
        var ledger = File.ReadAllBytes(w.LedgerPath);

        Assert.Equal(HttpStatusCode.Forbidden, await other.StatusAsync(Path));
        Assert.Equal(HttpStatusCode.Forbidden, await other.StatusAsync(Path + "/0"));
        Assert.Equal(HttpStatusCode.Unauthorized, await w.App.Open().StatusAsync(Path + "/0"));
        foreach (var method in new[] { HttpMethod.Post, HttpMethod.Put, HttpMethod.Patch, HttpMethod.Delete })
        {
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await w.Auditor.SendAsync(method, Path + "/0")).Status);
            Assert.Equal(HttpStatusCode.MethodNotAllowed, (await w.Auditor.SendAsync(method, Path)).Status);
        }

        Assert.Equal(ledger, File.ReadAllBytes(w.LedgerPath));
    }

    [Fact]
    public async Task The_detail_carries_no_key_path_or_internal_user_id()
    {
        using var w = await WithAnApprovedOrderAsync();
        var approver = (await w.App.UserAsync("approver@example.test")).Id;

        var text = (await DetailAsync(w, "OrderApproved")).ToString();

        Assert.DoesNotContain(approver, text);
        Assert.DoesNotContain("PRIVATE", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(w.App.Folder, text);
        Assert.DoesNotContain("signing.key", text);
    }
}
