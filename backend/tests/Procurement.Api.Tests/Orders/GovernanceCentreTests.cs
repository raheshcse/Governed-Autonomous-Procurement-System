using System.Net;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Identity;
using SuperSemantics.Vsl;

namespace Procurement.Api.Tests.Orders;

/// <summary>The Governance Centre: the rules that are really active, real results, and no record for an Administrator.</summary>
public sealed class GovernanceCentreTests
{
    private static async Task<JsonElement> CentreAsync(Identity.Browser who)
    {
        var (status, json) = await who.GetAsync("/api/governance");
        Assert.True(status == HttpStatusCode.OK, $"{(int)status} {json}");
        return json;
    }

    [Fact]
    public async Task The_shown_rules_are_those_of_the_active_specification()
    {
        using var w = await OrderWorld.StartAsync();
        var active = w.App.Services.GetRequiredService<Specification>();

        var centre = await CentreAsync(w.Auditor);

        Assert.Equal((active.Name, active.Version, true), (centre.GetProperty("specification").GetProperty("name").GetString(), centre.GetProperty("specification").GetProperty("version").GetString(),
            centre.GetProperty("specification").GetProperty("verifiedBeforeActivation").GetBoolean()));
        var gates = centre.GetProperty("gates").EnumerateArray().ToList();
        Assert.Equal(["INV-01", "INV-02", "INV-03", "INV-04", "PRE-01", "PRE-02"], gates.Select(g => g.GetProperty("code").GetString()));
        Assert.Equal(active.Invariants.Select(i => i.Description).Concat(active.PreNodes.Select(p => p.Description)), gates.Select(g => g.GetProperty("rule").GetString()));
        Assert.All(gates, g => Assert.Equal(g.GetProperty("kind").GetString() == "Precondition", g.GetProperty("gamma").ValueKind == JsonValueKind.Object));
        Assert.All(gates.Where(g => g.GetProperty("gamma").ValueKind == JsonValueKind.Object), g => Assert.Equal(1.10, g.GetProperty("gamma").GetProperty("mustExceed").GetDouble(), 6));
        Assert.False(centre.GetProperty("terminalStates")[0].GetProperty("anyGateEntersIt").GetBoolean());
        Assert.Equal("NothingRecorded", centre.GetProperty("assurance").GetProperty("orderLedger").GetString()); // nothing to verify is not "verified"
    }

    [Fact]
    public async Task Results_are_counted_for_both_roles_but_only_the_Auditor_gets_records()
    {
        using var w = await OrderWorld.StartAsync();
        var order = await w.SubmitAsync();
        using var administrator = await w.App.SignedInAsync(HumanRoles.Administrator);

        var forAuditor = await CentreAsync(w.Auditor);
        var forAdministrator = await CentreAsync(administrator);

        Assert.Equal((1, 1, 0), (forAuditor.GetProperty("outcomes").GetProperty("checks").GetInt32(), forAuditor.GetProperty("outcomes").GetProperty("allowed").GetInt32(), forAuditor.GetProperty("outcomes").GetProperty("denied").GetInt32()));
        Assert.Equal(forAuditor.GetProperty("outcomes").ToString(), forAdministrator.GetProperty("outcomes").ToString());
        Assert.Equal("Verified", forAdministrator.GetProperty("assurance").GetProperty("orderLedger").GetString());
        Assert.Equal(OrderWorld.Id(order), forAuditor.GetProperty("recentChecks")[0].GetProperty("orderId").GetInt32());
        Assert.Equal(JsonValueKind.Null, forAdministrator.GetProperty("recentChecks").ValueKind);
        Assert.DoesNotContain("PO-", forAdministrator.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public async Task An_Auditor_gets_only_checks_of_orders_in_scope()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        using var elsewhere = await w.App.SignedInAsync(HumanRoles.Auditor, "elsewhere@example.test", ("Maintenance", AccessGrant.Any, null));

        var centre = await CentreAsync(elsewhere);

        Assert.Equal((0, 0), (centre.GetProperty("outcomes").GetProperty("checks").GetInt32(), centre.GetProperty("recentChecks").GetArrayLength()));
    }

    [Fact]
    public async Task A_changed_ledger_is_reported_and_never_shown_as_verified()
    {
        using var w = await OrderWorld.StartAsync();
        await w.SubmitAsync();
        File.WriteAllText(w.LedgerPath, File.ReadAllText(w.LedgerPath).Replace("Allowed", "Refused", StringComparison.Ordinal));

        var assurance = (await CentreAsync(w.Auditor)).GetProperty("assurance");

        Assert.NotEqual("Verified", assurance.GetProperty("orderLedger").GetString());
        Assert.Equal("LEDGER_INVALID", assurance.GetProperty("orderLedgerProblem").GetString());
    }
}
