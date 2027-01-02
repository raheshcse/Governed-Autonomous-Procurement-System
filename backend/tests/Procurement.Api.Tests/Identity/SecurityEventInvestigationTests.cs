using System.Net;
using System.Text.Json;
using Procurement.Identity;

namespace Procurement.Api.Tests.Identity;

/// <summary>What an Auditor can ask about sign-ins and refused access.</summary>
public sealed class SecurityEventInvestigationTests : IDisposable
{
    private readonly IdentityWorld _w = new();

    public void Dispose() => _w.Dispose();

    private static async Task<List<JsonElement>> EventsAsync(Browser who, string query)
    {
        var (status, json) = await who.GetAsync("/api/audit/security-events" + query);
        Assert.True(status == HttpStatusCode.OK, $"{(int)status} {json}");
        return json.EnumerateArray().ToList();
    }

    [Fact]
    public async Task Events_can_be_narrowed_by_type_person_kind_and_time()
    {
        using var auditor = await _w.SignedInAsync(HumanRoles.Auditor);
        using var approver = await _w.SignedInAsync(HumanRoles.Approver);
        await approver.StatusAsync("/api/admin/accounts"); // refused

        var denied = await EventsAsync(auditor, "?type=AccessDenied");
        var alerts = await EventsAsync(auditor, "?alertsOnly=true");
        var ofApprover = await EventsAsync(auditor, "?account=APPROVER@");
        var all = await EventsAsync(auditor, "?take=200");

        Assert.Equal("approver@example.test", Assert.Single(denied).GetProperty("account").GetString());
        Assert.All(alerts, e => Assert.Contains(e.GetProperty("type").GetString(), new[] { "AccessDenied", "SignInFailed", "AccountLockedOut", "SignInPaused", "OrderSecurityFailure", "EvidenceLedgerFailure" }));
        Assert.True(alerts.Count >= 1 && alerts.Count < all.Count);
        Assert.NotEmpty(ofApprover);
        Assert.All(ofApprover, e => Assert.Contains("approver@example.test", new[] { e.GetProperty("account").GetString(), e.GetProperty("actor").GetString() }));
        Assert.Empty(await EventsAsync(auditor, "?account=nobody-has-this-address"));
        Assert.Empty(await EventsAsync(auditor, "?from=2099-01-01T00:00:00Z"));
        Assert.Equal(all.Count, (await EventsAsync(auditor, "?take=200&to=2099-01-01T00:00:00Z")).Count);
        Assert.Equal(HttpStatusCode.BadRequest, await auditor.StatusAsync("/api/audit/security-events?from=yesterday"));
    }

    [Fact]
    public async Task The_summary_counts_what_is_stored()
    {
        using var auditor = await _w.SignedInAsync(HumanRoles.Auditor);
        using var approver = await _w.SignedInAsync(HumanRoles.Approver);
        await approver.StatusAsync("/api/admin/accounts");

        var summary = (await auditor.GetAsync("/api/audit/security-events/summary")).Json;
        var all = await EventsAsync(auditor, "?take=200");

        Assert.Equal(all.Count, summary.GetProperty("total").GetInt32());
        Assert.Equal(all.GroupBy(e => e.GetProperty("type").GetString()).ToDictionary(g => g.Key!, g => g.Count()),
            summary.GetProperty("byType").EnumerateArray().ToDictionary(t => t.GetProperty("type").GetString()!, t => t.GetProperty("count").GetInt32()));
        Assert.Equal((await EventsAsync(auditor, "?alertsOnly=true")).Count, summary.GetProperty("alertsLast7Days").GetInt32());
    }

    [Fact]
    public async Task Every_API_answer_forbids_guessing_its_type_framing_and_storing()
    {
        using var b = _w.Open();
        using var refused = await b.Http.GetAsync("/api/orders");
        using var open = await b.Http.GetAsync("/api/auth/session");

        foreach (var answer in new[] { refused, open })
        {
            Assert.Equal("nosniff", Assert.Single(answer.Headers.GetValues("X-Content-Type-Options")));
            Assert.Contains("frame-ancestors 'none'", Assert.Single(answer.Headers.GetValues("Content-Security-Policy")));
            Assert.Equal("no-referrer", Assert.Single(answer.Headers.GetValues("Referrer-Policy")));
            Assert.Contains("no-store", answer.Headers.CacheControl!.ToString());
        }
    }
}
