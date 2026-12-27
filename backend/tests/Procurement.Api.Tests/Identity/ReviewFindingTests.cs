using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Identity;

namespace Procurement.Api.Tests.Identity;

/// <summary>Phase 10: one test for each point of the security review, and for each check that could be removed without another test failing.</summary>
public sealed class ReviewFindingTests : IDisposable
{
    private readonly IdentityWorld _w = new();

    public void Dispose() => _w.Dispose();

    // ---------- a change made while a request is waiting ----------

    [Theory]
    [InlineData("password reset")]
    [InlineData("end sessions")]
    [InlineData("disable")]
    public async Task A_request_that_was_already_waiting_gets_no_new_session_after_the_account_was_changed(string change)
    {
        using var setUp = await _w.SignedInAsync(HumanRoles.Requester);
        const string email = "requester@example.test";
        using var b = _w.Open();
        await b.SignInAsync(email);

        var (status, _) = await WhileTheAccountIsBusyAsync(email, () => b.PostAsync("/api/auth/password", new { currentPassword = _w.Passwords[email], newPassword = TestSignIn.NewPassword() }), () => ChangeAsync(email, change));

        Assert.Equal(HttpStatusCode.Unauthorized, status);
        Assert.Equal("SignedOut", await b.StageAsync());
        Assert.Equal(0, await _w.DbAsync(db => db.Sessions.CountAsync(s => s.RevokedAtUtc == null)));
    }

    private Task ChangeAsync(string email, string change) => _w.OperateAsync(email, (a, u) => change switch
    {
        "password reset" => a.SetPasswordAsync(u, TestSignIn.NewPassword(), false),
        "disable" => a.SetDisabledAsync(u, true),
        _ => a.RevokeSessionsAsync(u),
    });

    /// <summary>Holds the account's turn, so that the request passes the check at the door and then waits; changes the account; lets the request go on.</summary>
    private static async Task<T> WhileTheAccountIsBusyAsync<T>(string email, Func<Task<T>> request, Func<Task> change)
    {
        var turns = (SemaphoreSlim[])typeof(SignInService).GetField("Turns", BindingFlags.NonPublic | BindingFlags.Static)!.GetValue(null)!;
        var turn = turns[(uint)string.GetHashCode(email.ToUpperInvariant(), StringComparison.Ordinal) % turns.Length];
        await turn.WaitAsync();
        Task<T> waiting;
        try
        {
            waiting = request();
            await Task.Delay(1000);
            Assert.False(waiting.IsCompleted, "The request did not wait for the account.");
            await change();
        }
        finally
        {
            turn.Release();
        }

        return await waiting;
    }

    // ---------- the check of the session itself ----------

    [Theory]
    [InlineData("stamp")]
    [InlineData("disabled")]
    public async Task A_session_is_refused_from_the_account_alone_even_when_its_own_row_was_not_revoked(string what)
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester);

        await _w.DbAsync(db => what == "stamp"
            ? db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.SecurityStamp, "another"))
            : db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.IsDisabled, true)));

        Assert.Equal(HttpStatusCode.Unauthorized, await b.StatusAsync("/api/products"));
    }

    [Fact]
    public async Task A_scope_that_belongs_to_another_role_is_not_honoured()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester);
        var id = (await _w.UserAsync("requester@example.test")).Id;
        await _w.DbAsync(db =>
        {
            db.AccessGrants.Add(new AccessGrant { UserId = id, Role = HumanRoles.Approver, Department = "Manufacturing", CostCentreCode = "MFG-001", MaxTransactionCents = 100 });
            return db.SaveChangesAsync();
        });

        Assert.Equal(HttpStatusCode.Forbidden, (await b.PostAsync("/api/procurement/runs", new { message = "I need a stapler", industryCode = "general", costCentreCode = "MFG-001" })).Status);
    }

    // ---------- guessing with an open session, and the request limit ----------

    [Fact]
    public async Task An_open_session_cannot_be_used_to_guess_the_password()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester);
        var right = _w.Passwords["requester@example.test"];
        const string path = "/api/auth/password";
        static object Body(string password) => new { currentPassword = password, newPassword = TestSignIn.NewPassword() };

        for (var i = 0; i < 5; i++)
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await b.PostAsync(path, Body($"wrong-{i}"))).Status);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await b.PostAsync(path, Body(right))).Status);
        Assert.NotNull((await _w.UserAsync("requester@example.test")).LockoutEnd);
    }

    [Fact]
    public async Task The_password_change_step_is_limited_per_address_too()
    {
        using var w = new IdentityWorld();
        w.Settings["Identity:SignInAttemptsPerMinute"] = "2";
        using var b = await w.SignedInAsync(HumanRoles.Requester); // the first
        var wrong = new { currentPassword = "wrong", newPassword = TestSignIn.NewPassword() };
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.PostAsync("/api/auth/password", wrong)).Status); // the second

        Assert.Equal(HttpStatusCode.TooManyRequests, (await b.PostAsync("/api/auth/password", wrong)).Status);
    }

    [Fact]
    public async Task Requests_without_the_CSRF_token_do_not_use_up_the_attempts()
    {
        using var w = new IdentityWorld();
        w.Settings["Identity:SignInAttemptsPerMinute"] = "3";
        var email = await w.AddAsync(HumanRoles.Requester);
        using var other = w.Open();
        for (var i = 0; i < 10; i++)
        {
            using var response = await other.Http.PostAsync("/api/auth/login", new StringContent("{}", Encoding.UTF8, "text/plain"));
            Assert.NotEqual(HttpStatusCode.TooManyRequests, response.StatusCode);
            using var json = await other.Http.PostAsJsonAsync("/api/auth/login", new { email = "x@example.test", password = "x" });
            Assert.Equal(HttpStatusCode.BadRequest, json.StatusCode);
        }

        using var b = w.Open();
        Assert.Equal("Full", await b.SignInAsync(email));
    }

    [Fact]
    public async Task A_CSRF_token_from_an_earlier_session_of_the_same_person_is_refused()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester);
        var earlier = b.Csrf;
        await b.PostAsync("/api/auth/logout");
        await b.SignInAsync("requester@example.test");
        var now = b.Csrf;

        b.Csrf = earlier;
        var (status, json) = await b.PostAsync("/api/auth/logout");
        Assert.Equal((HttpStatusCode.BadRequest, "CSRF_TOKEN_INVALID"), (status, json.GetProperty("code").GetString()));

        b.Csrf = now;
        Assert.Equal(HttpStatusCode.OK, (await b.PostAsync("/api/auth/logout")).Status);
    }

    [Theory]
    [InlineData("\uFFFE@example.test")]
    [InlineData("a\uFFFEb")]
    public async Task An_address_that_cannot_be_read_is_an_ordinary_refusal(string email)
    {
        using var b = _w.Open();
        var (status, json) = await b.TryAsync(email, "whatever");
        Assert.Equal((HttpStatusCode.Unauthorized, "SIGN_IN_FAILED"), (status, json.GetProperty("code").GetString()));

        using var admin = await _w.SignedInAsync(HumanRoles.Administrator);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsync("/api/admin/accounts", new { email, role = "Requester" })).Status);
    }

    // ---------- behind a proxy ----------

    [Theory]
    [InlineData(null, "10.0.0.9")]
    [InlineData("10.0.0.9", "198.51.100.7")]
    [InlineData("10.0.0.8", "10.0.0.9")]
    public async Task The_forwarded_address_is_believed_only_from_a_listed_proxy(string? listed, string recorded)
    {
        if (listed is not null)
        {
            _w.Settings["Identity:TrustedProxies:0"] = listed;
        }

        using var proxied = _w.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddSingleton<IStartupFilter>(new ComesFrom("10.0.0.9"))));
        using var http = proxied.CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost") });
        var csrf = (await http.GetFromJsonAsync<System.Text.Json.JsonElement>("/api/auth/session")).GetProperty("csrfToken").GetString();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { email = "nobody@example.test", password = "x" }) };
        request.Headers.Add("X-CSRF-Token", csrf);
        request.Headers.Add("X-Forwarded-For", "198.51.100.7");
        using var response = await http.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using var scope = proxied.Services.CreateScope();
        Assert.Equal(recorded, (await scope.ServiceProvider.GetRequiredService<HumanIdentityDbContext>().SecurityEvents.AsNoTracking().SingleAsync()).RemoteAddress);
    }

    private sealed class ComesFrom(string address) : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, then) =>
            {
                http.Connection.RemoteIpAddress = IPAddress.Parse(address);
                return then(http);
            });
            next(app);
        };
    }
}
