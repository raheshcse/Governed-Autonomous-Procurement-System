using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Identity;

namespace Procurement.Api.Tests.Identity;

/// <summary>Phase 10: what each role may do, scopes and limits, the administrator's page, the events, and the wall between people and the AI agent. All checks are made on the server.</summary>
public sealed class AccessTests : IDisposable
{
    private readonly IdentityWorld _w = new();

    public void Dispose() => _w.Dispose();

    private static readonly object Run = new { message = "I need a stapler", industryCode = "general" };

    // ---------- roles ----------

    [Theory]
    [InlineData(HumanRoles.Administrator, 403, 403, 200, 403, 403)]
    [InlineData(HumanRoles.Requester, 200, 200, 403, 403, 403)]
    [InlineData(HumanRoles.Approver, 200, 403, 403, 403, 403)]
    [InlineData(HumanRoles.Auditor, 200, 403, 403, 200, 200)]
    public async Task Each_role_reaches_only_its_own_functions(string role, int catalogue, int run, int accounts, int events, int ledgerEvents)
    {
        using var b = await _w.SignedInAsync(role);

        Assert.Equal((catalogue, catalogue, catalogue), ((int)await b.StatusAsync("/api/products"), (int)await b.StatusAsync("/api/suppliers"), (int)await b.StatusAsync("/api/categories")));
        Assert.Equal(run, (int)(await b.PostAsync("/api/procurement/runs", Run)).Status);
        Assert.Equal(accounts, (int)await b.StatusAsync("/api/admin/accounts"));
        Assert.Equal(events, (int)await b.StatusAsync("/api/audit/security-events"));
        Assert.Equal(ledgerEvents, (int)await b.StatusAsync("/api/audit/ledger-events"));
        Assert.Contains(await _w.EventsAsync($"{role.ToLowerInvariant()}@example.test"), e => e.StartsWith("AccessDenied:", StringComparison.Ordinal));
    }

    private static readonly string[] Readers = [HumanRoles.Requester, HumanRoles.Approver, HumanRoles.Auditor]; // the Administrator manages accounts and takes no part in procurement

    private static readonly string[] Everyone = [HumanRoles.Administrator, HumanRoles.Requester, HumanRoles.Approver, HumanRoles.Auditor];

    /// <summary>Every endpoint that a completely signed-in person can meet, and the roles that may use it. A new endpoint without a line here fails the test.</summary>
    private static readonly Dictionary<string, string[]> WhoMayUse = new()
    {
        ["GET api/products"] = Readers, ["GET api/products/{id:int}"] = Readers,
        ["GET api/suppliers"] = Readers, ["GET api/suppliers/{id:int}"] = Readers,
        ["GET api/categories"] = Readers, ["GET api/categories/{id:int}"] = Readers,
        ["POST api/procurement/runs"] = [HumanRoles.Requester],
        ["GET api/audit/security-events"] = [HumanRoles.Auditor], ["GET api/audit/security-events/summary"] = [HumanRoles.Auditor],
        ["GET api/audit/ledger-events"] = [HumanRoles.Auditor], ["GET api/audit/ledger-events/{sequence:int}"] = [HumanRoles.Auditor],
        ["GET api/assistant/conversations"] = [HumanRoles.Requester],
        ["POST api/assistant/conversations"] = [HumanRoles.Requester],
        ["GET api/assistant/conversations/{conversationId}"] = [HumanRoles.Requester],
        ["POST api/assistant/conversations/{conversationId}/offline-turns"] = [HumanRoles.Requester],
        ["DELETE api/assistant/conversations/{conversationId}"] = [HumanRoles.Requester],
        ["DELETE api/assistant/conversations"] = [HumanRoles.Requester],
        ["GET api/admin/accounts"] = [HumanRoles.Administrator], ["POST api/admin/accounts"] = [HumanRoles.Administrator],
        ["PUT api/admin/accounts/{id}/role"] = [HumanRoles.Administrator], ["POST api/admin/accounts/{id}/scopes"] = [HumanRoles.Administrator],
        ["POST api/admin/accounts/{id}/scopes/remove"] = [HumanRoles.Administrator], ["POST api/admin/accounts/{id}/disable"] = [HumanRoles.Administrator],
        ["POST api/admin/accounts/{id}/enable"] = [HumanRoles.Administrator], ["POST api/admin/accounts/{id}/unlock"] = [HumanRoles.Administrator],
        ["POST api/admin/accounts/{id}/end-sessions"] = [HumanRoles.Administrator],
        // Orders (Phases 11 and 12). The Administrator may look at the progress of orders, and do nothing to them.
        ["GET api/orders"] = Everyone, ["GET api/orders/{id:int}"] = Everyone, ["GET api/orders/overview"] = Everyone,
        // The rules and their results. Single checks of orders are only in the Auditor's answer: see GovernanceCentreTests.
        ["GET api/governance"] = [HumanRoles.Administrator, HumanRoles.Auditor],
        ["POST api/orders"] = [HumanRoles.Requester], ["POST api/orders/{id:int}/evaluate"] = [HumanRoles.Requester],
        ["POST api/orders/{id:int}/execute"] = [HumanRoles.Requester], ["POST api/orders/{id:int}/cancel"] = [HumanRoles.Requester],
        ["POST api/orders/{id:int}/review"] = [HumanRoles.Approver], ["POST api/orders/{id:int}/approve"] = [HumanRoles.Approver], ["POST api/orders/{id:int}/reject"] = [HumanRoles.Approver],
        ["GET api/orders/{id:int}/evidence"] = [HumanRoles.Auditor],
        ["GET api/recommendations"] = [HumanRoles.Requester],
        ["GET api/audit/compliance-report"] = [HumanRoles.Auditor],
    };

    /// <summary>The login's own endpoints and the two health checks: they depend on the step of the login, not on the role, and have their own tests.</summary>
    private static readonly string[] NotByRole =
    [
        "GET /health/live", "GET /health/ready", "GET api/auth/session", "POST api/auth/login", "POST api/auth/logout",
        "POST api/auth/password",
    ];

    [Theory]
    [InlineData(HumanRoles.Administrator)]
    [InlineData(HumanRoles.Requester)]
    [InlineData(HumanRoles.Approver)]
    [InlineData(HumanRoles.Auditor)]
    public async Task The_server_allows_each_role_exactly_its_endpoints(string role)
    {
        var found = _w.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .SelectMany(e => e.Metadata.GetMetadata<HttpMethodMetadata>() is { } m ? m.HttpMethods.Select(v => $"{v} {e.RoutePattern.RawText}") : [$"GET {e.RoutePattern.RawText}"]).Distinct().ToList();
        Assert.Equal(WhoMayUse.Keys.Concat(NotByRole).Order(StringComparer.Ordinal), found.Order(StringComparer.Ordinal));
        using var b = await _w.SignedInAsync(role);

        var wrong = new List<string>();
        foreach (var (endpoint, roles) in WhoMayUse)
        {
            var parts = endpoint.Split(' ');
            var path = "/" + System.Text.RegularExpressions.Regex.Replace(parts[1], @"\{[^}]+\}", "999999");
            var status = (await b.SendAsync(new HttpMethod(parts[0]), path)).Status;
            var refused = status == HttpStatusCode.Forbidden;
            if (status == HttpStatusCode.Unauthorized || refused == roles.Contains(role) || (int)status >= 500)
            {
                wrong.Add($"{endpoint}: {(int)status}");
            }
        }

        Assert.Empty(wrong);
    }

    [Fact]
    public async Task Every_endpoint_is_closed_without_a_login_except_the_named_ones()
    {
        var endpoints = _w.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>().ToList();
        var open = endpoints.Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is not null).Select(e => e.RoutePattern.RawText!).Order().ToArray();
        Assert.Equal(["/health/live", "/health/ready", "api/auth/login", "api/auth/session"], open);

        using var b = _w.Open();
        await b.StageAsync();
        var closed = endpoints.Where(e => e.Metadata.GetMetadata<IAllowAnonymous>() is null).ToList();
        Assert.True(closed.Count >= 19, closed.Count.ToString());
        foreach (var e in closed)
        {
            var path = "/" + System.Text.RegularExpressions.Regex.Replace(e.RoutePattern.RawText!, @"\{[^}]+\}", "1");
            foreach (var method in e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods)
            {
                Assert.True((await b.SendAsync(new HttpMethod(method), path)).Status == HttpStatusCode.Unauthorized, method + " " + path);
            }
        }
    }

    [Fact]
    public async Task The_Auditor_can_change_nothing_but_the_own_login()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Auditor);
        var changing = _w.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>()
            .Where(e => e.Metadata.GetMetadata<HttpMethodMetadata>() is { } m && !m.HttpMethods.Contains("GET") && !e.RoutePattern.RawText!.StartsWith("api/auth/", StringComparison.Ordinal)).ToList();
        Assert.True(changing.Count >= 9, changing.Count.ToString());
        foreach (var e in changing)
        {
            var path = "/" + System.Text.RegularExpressions.Regex.Replace(e.RoutePattern.RawText!, @"\{[^}]+\}", "1");
            Assert.True((await b.SendAsync(new HttpMethod(e.Metadata.GetMetadata<HttpMethodMetadata>()!.HttpMethods[0]), path)).Status == HttpStatusCode.Forbidden, path);
        }
    }

    [Fact]
    public async Task What_the_browser_claims_about_its_role_has_no_effect()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester);
        b.Http.DefaultRequestHeaders.Add("X-Role", "Administrator");
        b.Http.DefaultRequestHeaders.Add("X-User", "administrator@example.test");
        b.Http.DefaultRequestHeaders.Add("Authorization", "Bearer Administrator");
        Assert.Equal(HttpStatusCode.Forbidden, await b.StatusAsync("/api/admin/accounts?role=Administrator"));
        Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsync("/api/admin/accounts", new { email = "x@example.test", role = "Administrator" })).Status);
    }

    [Fact]
    public async Task A_removed_role_ends_the_access_and_an_assigned_one_gives_only_its_own()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester, null, ("Manufacturing", "MFG-001", null));
        const string email = "requester@example.test";

        await _w.OperateAsync(email, (a, u) => a.SetRoleAsync(u, HumanRoles.Auditor));

        Assert.Equal("Full", await b.SignInAsync(email));
        Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsync("/api/procurement/runs", Run)).Status);
        Assert.Equal(HttpStatusCode.OK, await b.StatusAsync("/api/audit/security-events"));
        Assert.Equal(0, await _w.DbAsync(db => db.AccessGrants.CountAsync())); // scopes do not travel to another role
        var events = await _w.EventsAsync(email);
        Assert.Contains("RoleRemoved:Requester", events);
        Assert.Contains("RoleAssigned:Auditor", events);

        await _w.OperateAsync(email, (a, u) => a.SetRoleAsync(u, null));
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.TryAsync(email, _w.Passwords[email])).Status);
        await Assert.ThrowsAsync<AccountRefusedException>(() => _w.OperateAsync(email, (a, u) => a.SetRoleAsync(u, "Superuser")));
        var refused = await Assert.ThrowsAnyAsync<Exception>(() => _w.DbAsync(db => db.Database.ExecuteSqlRawAsync("UPDATE AspNetUsers SET Role='Superuser'"))); // the database knows the four roles too
        Assert.Contains("CK_Users_Role", refused.Message); // refused by the role rule, not by a mistake in this statement
    }

    // ---------- the scope of a request ----------

    [Theory]
    [InlineData("MFG-001", 200)]
    [InlineData("mfg-001 ", 200)]
    [InlineData("MNT-001", 403)]
    [InlineData("NO-SUCH-CENTRE", 200)] // no budget record: governance answers it, and clears nothing
    [InlineData(null, 200)]
    public async Task A_Requester_can_only_ask_for_cost_centres_in_the_own_scope(string? costCentre, int expected)
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester, null, ("Manufacturing", "MFG-001", null));

        var (status, json) = await b.PostAsync("/api/procurement/runs", new { message = "I need a stapler", industryCode = "general", costCentreCode = costCentre });

        Assert.Equal(expected, (int)status);
        if (expected == 200)
        {
            Assert.Contains($"ProcurementRunRequested:run {json.GetProperty("runId").GetString()}", await _w.EventsAsync("requester@example.test")); // a run can be traced to a person
        }
        else
        {
            Assert.Equal("COST_CENTRE_NOT_IN_SCOPE", json.GetProperty("code").GetString());
        }
    }

    [Fact]
    public async Task Without_any_scope_a_Requester_has_no_cost_centre_at_all()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester);
        Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsync("/api/procurement/runs", new { message = "I need a stapler", industryCode = "general", costCentreCode = "MFG-001" })).Status);
    }

    [Fact]
    public async Task Nobody_can_continue_or_read_the_half_finished_request_of_somebody_else()
    {
        using var one = await _w.SignedInAsync(HumanRoles.Requester, "one@example.test");
        using var two = await _w.SignedInAsync(HumanRoles.Requester, "two@example.test");
        _w.Model.Normalize = i => i.Message.Contains("secret") ? new NormalizedRequestDraft { ItemDescription = "secret-project stapler" } : new NormalizedRequestDraft { Quantity = 3 };
        var (_, first) = await one.PostAsync("/api/procurement/runs", new { message = "secret", industryCode = "general" });
        var conversationId = first.GetProperty("conversationId").GetString();
        Assert.Equal("ClarificationNeeded", first.GetProperty("status").GetString());

        var (_, stranger) = await two.PostAsync("/api/procurement/runs", new { message = "3", industryCode = "general", conversationId });
        var (_, owner) = await one.PostAsync("/api/procurement/runs", new { message = "3", industryCode = "general", conversationId });

        Assert.DoesNotContain("secret-project", stranger.ToString());
        Assert.Contains("secret-project", owner.ToString());
    }

    // ---------- the rule for a single record (the ground for Phase 11; no endpoint decides anything) ----------

    private static readonly (string, string, long?)[] Approver = [("Manufacturing", "MFG-001", 500_000)];

    private async Task<bool> MayAsync(string email, ProcurementOperation operation, ProcurementResource resource, Func<ClaimsPrincipal, ClaimsPrincipal>? change = null)
    {
        var user = await _w.UserAsync(email);
        var principal = SignInService.Principal(user, SessionStage.Full, "t");
        return await _w.WithAsync(async s => (await s.GetRequiredService<IAuthorizationService>().AuthorizeAsync(change?.Invoke(principal) ?? principal, resource, new ProcurementRequirement(operation))).Succeeded);
    }

    [Theory]
    [InlineData("Manufacturing", "MFG-001", 500_000L, true)]
    [InlineData("manufacturing", "mfg-001", 1L, true)]
    [InlineData("Manufacturing", "MFG-001", 500_001L, false)] // over the limit by one cent
    [InlineData("Manufacturing", "MFG-002", 1L, false)] // other cost centre
    [InlineData("Maintenance", "MFG-001", 1L, false)] // other department
    [InlineData("Manufacturing", "MFG-001", null, false)] // what is not known counts as no
    [InlineData("Manufacturing", "MFG-001", -1L, false)]
    [InlineData(null, "MFG-001", 1L, false)]
    [InlineData("Manufacturing", null, 1L, false)]
    [InlineData("*", "*", 1L, false)]
    public async Task An_Approver_has_authority_only_in_the_assigned_department_cost_centre_and_limit(string? department, string? costCentre, long? cents, bool expected)
    {
        var email = await _w.AddAsync(HumanRoles.Approver, null, Approver);
        Assert.Equal(expected, await MayAsync(email, ProcurementOperation.Decide, new("somebody-else", department, costCentre, cents)));
    }

    [Fact]
    public async Task Nobody_decides_about_the_own_request_and_no_other_role_decides_at_all()
    {
        var approver = await _w.AddAsync(HumanRoles.Approver, null, Approver);
        var id = (await _w.UserAsync(approver)).Id;
        ProcurementResource Record(string? requestedBy) => new(requestedBy, "Manufacturing", "MFG-001", 100);
        Assert.True(await MayAsync(approver, ProcurementOperation.Decide, Record("somebody-else")));
        Assert.False(await MayAsync(approver, ProcurementOperation.Decide, Record(id)));
        Assert.False(await MayAsync(approver, ProcurementOperation.Decide, Record(null))); // an unknown requester could be the approver
        Assert.False(await MayAsync(approver, ProcurementOperation.Request, Record(id)));

        var requester = await _w.AddAsync(HumanRoles.Requester, null, ("Manufacturing", "*", null));
        var auditor = await _w.AddAsync(HumanRoles.Auditor, null, ("*", "*", null));
        var administrator = await _w.AddAsync(HumanRoles.Administrator);
        var own = (await _w.UserAsync(requester)).Id;
        foreach (var other in new[] { requester, auditor, administrator })
        {
            Assert.False(await MayAsync(other, ProcurementOperation.Decide, Record("somebody-else")));
        }

        Assert.True(await MayAsync(requester, ProcurementOperation.Request, Record(own)));
        Assert.True(await MayAsync(requester, ProcurementOperation.View, Record(own)));
        Assert.False(await MayAsync(requester, ProcurementOperation.View, Record("somebody-else"))); // same scope, other person
        Assert.True(await MayAsync(auditor, ProcurementOperation.View, Record("somebody-else")));
        Assert.False(await MayAsync(auditor, ProcurementOperation.Request, Record("somebody-else")));
        Assert.False(await MayAsync(administrator, ProcurementOperation.View, Record("somebody-else")));
        Assert.False(await MayAsync(administrator, ProcurementOperation.Request, Record("somebody-else")));
    }

    [Theory]
    [InlineData(HumanClaims.Actor)]
    [InlineData(HumanClaims.Stage)]
    [InlineData(ClaimTypes.Role)]
    [InlineData(ClaimTypes.NameIdentifier)]
    public async Task Without_a_complete_human_login_there_is_no_authority(string missing)
    {
        var email = await _w.AddAsync(HumanRoles.Approver, null, Approver);
        Assert.False(await MayAsync(email, ProcurementOperation.Decide, new("somebody-else", "Manufacturing", "MFG-001", 1), p => new(new ClaimsIdentity(p.Claims.Where(c => c.Type != missing), "HumanSession"))));
    }

    [Fact]
    public async Task Authority_is_configured_per_account_and_read_fresh_each_time()
    {
        var email = await _w.AddAsync(HumanRoles.Approver, null, Approver);
        var record = new ProcurementResource("somebody-else", "Manufacturing", "MFG-001", 600_000);
        Assert.False(await MayAsync(email, ProcurementOperation.Decide, record));
        await _w.OperateAsync(email, (a, u) => a.GrantAsync(u, "MANUFACTURING", "mfg-001", 600_000));
        Assert.True(await MayAsync(email, ProcurementOperation.Decide, record));
        Assert.Equal(1, await _w.DbAsync(db => db.AccessGrants.CountAsync())); // replaced, not added
        await _w.OperateAsync(email, (a, u) => a.RemoveGrantAsync(u, "Manufacturing", "MFG-001"));
        Assert.False(await MayAsync(email, ProcurementOperation.Decide, record));
    }

    [Theory]
    [InlineData(HumanRoles.Approver, "Manufacturing", "MFG-001", null, "SCOPE_LIMIT")]
    [InlineData(HumanRoles.Approver, "Manufacturing", "MFG-001", 0L, "SCOPE_LIMIT")]
    [InlineData(HumanRoles.Requester, "Manufacturing", "MFG-001", 5L, "SCOPE_LIMIT")]
    [InlineData(HumanRoles.Approver, "*", "*", 5L, "SCOPE_TOO_WIDE")]
    [InlineData(HumanRoles.Requester, "*", "*", null, "SCOPE_TOO_WIDE")]
    [InlineData(HumanRoles.Auditor, "*", "MFG-001", null, "SCOPE_TOO_WIDE")]
    [InlineData(HumanRoles.Administrator, "Manufacturing", "*", null, "SCOPE_NOT_FOR_ROLE")]
    [InlineData(HumanRoles.Requester, " ", "*", null, "SCOPE_INCOMPLETE")]
    public async Task Scopes_that_make_no_sense_are_refused(string role, string department, string costCentre, long? cents, string code)
    {
        var email = await _w.AddAsync(role);
        Assert.Equal(code, (await Assert.ThrowsAsync<AccountRefusedException>(() => _w.OperateAsync(email, (a, u) => a.GrantAsync(u, department, costCentre, cents)))).Code);
    }

    // ---------- the administrator ----------

    [Fact]
    public async Task The_Administrator_manages_accounts_but_never_the_own_one_and_never_a_password()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Administrator);
        Assert.Equal(HttpStatusCode.NoContent, (await b.PostAsync("/api/admin/accounts", new { email = "new@example.test", role = "approver" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.PostAsync("/api/admin/accounts", new { email = "NEW@example.test", role = "Approver" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.PostAsync("/api/admin/accounts", new { email = "not an address", role = "Approver" })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.PostAsync("/api/admin/accounts", new { email = "x@example.test", role = "Root" })).Status);
        var user = await _w.UserAsync("new@example.test");
        Assert.Null(user.PasswordHash);
        Assert.Equal("Approver", user.Role);
        var path = "/api/admin/accounts/" + user.Id;

        Assert.Equal(HttpStatusCode.NoContent, (await b.PostAsync(path + "/scopes", new { department = "Manufacturing", costCentreCode = "mfg-001", maxTransactionCents = 100 })).Status);
        var listed = (await b.GetAsync("/api/admin/accounts")).Json.EnumerateArray().Single(a => a.GetProperty("email").GetString() == "new@example.test");
        Assert.Equal(("NoPassword", "MFG-001"), (listed.GetProperty("status").GetString(), listed.GetProperty("scopes")[0].GetProperty("costCentreCode").GetString()));
        foreach (var action in new[] { "disable", "enable", "unlock", "end-sessions" })
        {
            Assert.Equal(HttpStatusCode.NoContent, (await b.PostAsync($"{path}/{action}")).Status);
        }

        Assert.Equal(HttpStatusCode.NoContent, (await b.SendAsync(HttpMethod.Put, path + "/role", new { role = "Requester" })).Status);
        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync("/api/admin/accounts/nobody/disable")).Status);
        var actor = (await _w.UserAsync("administrator@example.test")).Id;
        Assert.All(await _w.DbAsync(db => db.SecurityEvents.Where(e => e.UserId == user.Id).ToListAsync()), e => Assert.Equal(actor, e.ActorId));
        Assert.Equal(["AccountCreated", "RoleAssigned", "ScopeGranted", "AccountDisabled", "AccountEnabled", "AccountUnlocked", "SessionsRevoked", "RoleRemoved", "RoleAssigned", "ScopeRemoved"],
            (await _w.EventsAsync("new@example.test")).Select(e => e.Split(':')[0]).ToArray());

        var own = "/api/admin/accounts/" + actor;
        Assert.Equal(HttpStatusCode.Forbidden, (await b.SendAsync(HttpMethod.Put, own + "/role", new { role = "Approver" })).Status);
        Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsync("/api/admin/accounts/administrator@example.test/disable")).Status); // also not by address
        Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsync(own + "/unlock")).Status);
        Assert.DoesNotContain(_w.Services.GetRequiredService<EndpointDataSource>().Endpoints.OfType<RouteEndpoint>(), e => e.RoutePattern.RawText!.Contains("register", StringComparison.OrdinalIgnoreCase) || e.RoutePattern.RawText.Contains("accounts/{id}/password", StringComparison.OrdinalIgnoreCase));
    }

    // ---------- events ----------

    [Fact]
    public async Task Security_events_can_only_be_added_and_a_change_is_never_saved_without_its_event()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Auditor);
        var (_, page) = await b.GetAsync("/api/audit/security-events?take=2");
        Assert.Equal(2, page.GetArrayLength());
        Assert.Equal("auditor@example.test", page[0].GetProperty("account").GetString());
        Assert.Equal(HttpStatusCode.BadRequest, await b.StatusAsync("/api/audit/security-events?take=100000"));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _w.DbAsync(async db =>
        {
            (await db.SecurityEvents.FirstAsync()).Detail = "changed";
            return await db.SaveChangesAsync();
        }));
        await Assert.ThrowsAsync<InvalidOperationException>(() => _w.DbAsync(async db =>
        {
            db.SecurityEvents.Remove(await db.SecurityEvents.FirstAsync());
            return await db.SaveChangesAsync();
        }));

        await _w.DbAsync(db => db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_events BEFORE INSERT ON SecurityEvents BEGIN SELECT RAISE(ABORT, 'full'); END"));
        await Assert.ThrowsAnyAsync<Exception>(() => _w.OperateAsync("auditor@example.test", (a, u) => a.SetRoleAsync(u, HumanRoles.Administrator)));
        Assert.Equal(HumanRoles.Auditor, (await _w.UserAsync("auditor@example.test")).Role);
        Assert.Equal(HttpStatusCode.Forbidden, await b.StatusAsync("/api/admin/accounts")); // a refusal stands even if it cannot be recorded
    }

    [Fact]
    public async Task A_run_is_answered_normally_when_the_requester_cannot_be_recorded()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester);
        await _w.DbAsync(db => db.Database.ExecuteSqlRawAsync("CREATE TRIGGER no_events BEFORE INSERT ON SecurityEvents BEGIN SELECT RAISE(ABORT, 'full'); END"));
        Assert.Equal(HttpStatusCode.OK, (await b.PostAsync("/api/procurement/runs", Run)).Status);
        lock (_w.Logs)
        {
            Assert.Contains(_w.Logs, l => l.Contains("could not be recorded"));
        }
    }

    // ---------- the agent ----------

    [Fact]
    public void The_agent_the_governance_and_the_ledger_know_nothing_about_people()
    {
        foreach (var assembly in new[] { "Procurement.Governance", "Procurement.Core", "Procurement.Infrastructure", "Procurement.AuditLedgerWriter", "Procurement.Incidents" })
        {
            Assert.DoesNotContain(System.Reflection.Assembly.Load(assembly).GetReferencedAssemblies(), a => a.Name == "Procurement.Identity");
        }

        var api = ApiFolder();
        var files = new[] { "Agent", "GovernanceAdapters", "Catalogue" }.SelectMany(f => Directory.EnumerateFiles(Path.Combine(api, f), "*.cs", SearchOption.AllDirectories)).ToList();
        Assert.True(files.Count > 15);
        Assert.All(files, f => Assert.DoesNotMatch(@"Procurement\.(Api\.)?Identity|ClaimsPrincipal|HttpContext|SignInAsync|HumanRoles", File.ReadAllText(f)));
        Assert.DoesNotContain("Agent", HumanRoles.All); // and there is no role for it
        Assert.Equal(4, HumanRoles.All.Count);
    }

    private static string ApiFolder()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(folder!.FullName, "Procurement.slnx")))
        {
            folder = folder.Parent;
        }

        return Path.Combine(folder.FullName, "src", "Procurement.Api");
    }

    [Fact]
    public async Task An_identity_that_is_not_a_signed_in_human_passes_no_policy()
    {
        var agent = new ClaimsPrincipal(new ClaimsIdentity([new(ClaimTypes.NameIdentifier, "agent"), new(ClaimTypes.Role, HumanRoles.Requester), new(HumanClaims.Actor, "agent"), new(HumanClaims.Stage, "Full")], "Agent"));
        await _w.WithAsync(async s =>
        {
            var service = s.GetRequiredService<IAuthorizationService>();
            foreach (var policy in typeof(Policies).GetFields().Select(f => (string)f.GetValue(null)!))
            {
                Assert.False((await service.AuthorizeAsync(agent, null, policy)).Succeeded, policy);
            }

            var fallback = await s.GetRequiredService<IAuthorizationPolicyProvider>().GetFallbackPolicyAsync();
            Assert.False((await service.AuthorizeAsync(agent, null, fallback!)).Succeeded);
            return true;
        });
    }

    [Fact]
    public async Task Being_signed_in_clears_nothing_in_governance()
    {
        _w.Model.Normalize = _ => new NormalizedRequestDraft { ItemDescription = "A4 copy paper", Quantity = 10 };
        _w.Model.Search = async (_, tools) =>
        {
            foreach (var c in (await tools.GetCategoriesAsync()).Data!)
            {
                await tools.SearchProductsAsync(categoryId: c.Id, maxResults: 25);
            }
        };
        _w.Model.Select = i => new SelectionDraft { SelectedProductIds = i.Candidates.Take(1).Select(c => c.Id).ToList(), Rationale = "x" };
        using var b = await _w.SignedInAsync(HumanRoles.Requester);

        var (status, json) = await b.PostAsync("/api/procurement/runs", new { message = "10 reams of A4 copy paper", industryCode = "general" }); // no cost centre: no budget evidence

        Assert.Equal(HttpStatusCode.OK, status);
        var governance = (await RecordedRun.WithAsync(_w.Services, json)).GetProperty("governance");
        Assert.False(governance.GetProperty("cleared").GetBoolean());
        Assert.Equal(6, governance.GetProperty("conditions").GetArrayLength());
        Assert.False(governance.GetProperty("procurementApproved").GetBoolean());
    }
}
