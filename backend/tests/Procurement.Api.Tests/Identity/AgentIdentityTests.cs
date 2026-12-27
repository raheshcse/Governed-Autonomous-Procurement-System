using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Identity;

namespace Procurement.Api.Tests.Identity;

/// <summary>The AI agent has an identity of its own: evidence names it, and it is neither a person nor any of the four roles.</summary>
public sealed class AgentIdentityTests : IDisposable
{
    private readonly IdentityWorld _w = new();

    public void Dispose() => _w.Dispose();

    [Fact]
    public async Task A_run_names_the_person_who_asked_and_separately_the_agent_that_worked()
    {
        using var requester = await _w.SignedInAsync(HumanRoles.Requester);
        using var auditor = await _w.SignedInAsync(HumanRoles.Auditor);
        var person = await _w.UserAsync("requester@example.test");

        var (status, json) = await requester.PostAsync("/api/procurement/runs", new { message = "I need a stapler", industryCode = "general" });
        Assert.Equal(HttpStatusCode.OK, status);
        var run = "run " + json.GetProperty("runId").GetString();

        var events = await _w.DbAsync(db => db.SecurityEvents.AsNoTracking().Where(e => e.Detail == run).OrderBy(e => e.Id).Select(e => new { e.Type, e.UserId, e.ActorId }).ToListAsync());
        Assert.Equal(
            [new { Type = "ProcurementRunRequested", UserId = (string?)person.Id, ActorId = (string?)person.Id }, new { Type = "AgentRunCompleted", UserId = (string?)person.Id, ActorId = (string?)"system:procurement-agent" }],
            events);

        var shown = (await auditor.GetAsync("/api/audit/security-events")).Json.EnumerateArray().Single(e => e.GetProperty("type").GetString() == "AgentRunCompleted");
        Assert.Equal(("requester@example.test", "system:procurement-agent"), (shown.GetProperty("account").GetString(), shown.GetProperty("actor").GetString()));
    }

    [Fact]
    public async Task The_agent_is_not_an_account_and_cannot_be_made_one()
    {
        await _w.AddAsync(HumanRoles.Requester);
        using var scope = _w.Services.CreateScope();
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();

        await Assert.ThrowsAsync<AccountRefusedException>(() => accounts.CreateAsync(SystemIdentities.ProcurementAgent, HumanRoles.Approver));

        Assert.False(await _w.DbAsync(db => db.Users.AnyAsync(u => u.Id.StartsWith("system:") || u.Email!.StartsWith("system:"))));
    }

    [Theory]
    [InlineData(HumanRoles.Administrator)]
    [InlineData(HumanRoles.Requester)]
    [InlineData(HumanRoles.Approver)]
    [InlineData(HumanRoles.Auditor)]
    public async Task The_agent_passes_no_permission_check_even_if_it_is_handed_a_role(string role)
    {
        using var scope = _w.Services.CreateScope();
        var authorization = scope.ServiceProvider.GetRequiredService<IAuthorizationService>();
        var provider = scope.ServiceProvider.GetRequiredService<IAuthorizationPolicyProvider>();
        ClaimsPrincipal Signed(string actor) => new(new ClaimsIdentity(
            [new(ClaimTypes.NameIdentifier, SystemIdentities.ProcurementAgent), new(ClaimTypes.Role, role), new(HumanClaims.Actor, actor), new(HumanClaims.Stage, nameof(SessionStage.Full))], "test"));
        var agent = Signed("agent");

        string[] policies = [Policies.AnySession, Policies.ChangePassword, Policies.ManageAccounts, Policies.ReadCatalogue, Policies.RequestProcurement, Policies.ReadSecurityEvents];
        foreach (var name in policies)
        {
            Assert.False((await authorization.AuthorizeAsync(agent, null, name)).Succeeded, name);
        }

        Assert.False((await authorization.AuthorizeAsync(agent, null, (await provider.GetFallbackPolicyAsync())!)).Succeeded);
        var record = new ProcurementResource("someone-else", "Manufacturing", "MFG-001", 100);
        foreach (var operation in Enum.GetValues<ProcurementOperation>())
        {
            Assert.False((await authorization.AuthorizeAsync(agent, record, new ProcurementRequirement(operation))).Succeeded, operation.ToString());
        }

        // The same claims for a person do pass, so the refusals above come from not being a person.
        Assert.True((await authorization.AuthorizeAsync(Signed(HumanClaims.Human), null, (await provider.GetFallbackPolicyAsync())!)).Succeeded);
    }
}
