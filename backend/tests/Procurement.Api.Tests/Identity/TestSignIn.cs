using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Tests.Identity;

/// <summary>
/// Signs a test client in through the real sign-in endpoint, as a Requester for all cost centres of the two sample departments. Nothing is replaced or switched off for it. The tests of
/// Phases 2 to 9 use it, so they also show that those phases still work behind the login. The password is random and new each time.
/// </summary>
internal static class TestSignIn
{
    public const string Requester = "test.requester@example.test";

    private static readonly ConditionalWeakTable<IServiceProvider, Lazy<(string Cookie, string Csrf)>> Known = [];

    /// <summary>Which application a client belongs to, so that a test can look at what that application recorded.</summary>
    private static readonly ConditionalWeakTable<HttpClient, IServiceProvider> Applications = [];

    public static IServiceProvider ApplicationOf(HttpClient client) => Applications.TryGetValue(client, out var services) ? services : throw new InvalidOperationException("Not a client of a test application.");

    public static string NewPassword() => "Aa1!" + Convert.ToHexString(RandomNumberGenerator.GetBytes(12)) + "xyz";

    /// <summary>
    /// Blocks until the client is signed in, because <c>ConfigureClient</c> cannot be async. A test that makes clients from several thread-pool threads at once must make one
    /// client first, or those threads all wait here and starve the pool.
    /// </summary>
    public static void AsRequester<T>(WebApplicationFactory<T> application, HttpClient client) where T : class
    {
        var (cookie, csrf) = Known.GetValue(application.Services, services => new(() => Task.Run(() => SignInAsync(services, Raw(application, client.BaseAddress!))).GetAwaiter().GetResult())).Value;
        client.DefaultRequestHeaders.Add("Cookie", cookie);
        client.DefaultRequestHeaders.Add("X-CSRF-Token", csrf);
        Applications.AddOrUpdate(client, application.Services);
    }

    /// <summary>A client without a login. A few tests use the real web server instead of the one in memory.</summary>
    private static HttpClient Raw<T>(WebApplicationFactory<T> application, Uri address) where T : class
    {
        try
        {
            return application.Server.CreateClient();
        }
        catch (NotSupportedException)
        {
            return new HttpClient { BaseAddress = address };
        }
    }

    private static async Task<(string Cookie, string Csrf)> SignInAsync(IServiceProvider services, HttpClient http)
    {
        using var open = http;
        var password = NewPassword();
        using (var scope = services.CreateScope())
        {
            var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
            HumanUser user;
            try
            {
                user = await accounts.RequireAsync(Requester);
            }
            catch (AccountRefusedException)
            {
                user = await accounts.CreateAsync(Requester, HumanRoles.Requester);
                await accounts.GrantAsync(user, "Manufacturing", AccessGrant.Any, null);
                await accounts.GrantAsync(user, "Maintenance", AccessGrant.Any, null);
            }

            await accounts.SetPasswordAsync(user, password, requireChange: false);
        }

        var before = await http.GetAsync("/api/auth/session");
        var csrfCookie = Cookies(before).Single();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login") { Content = JsonContent.Create(new { email = Requester, password }) };
        request.Headers.Add("Cookie", csrfCookie);
        request.Headers.Add("X-CSRF-Token", await CsrfAsync(before));
        var after = await http.SendAsync(request);
        after.EnsureSuccessStatusCode();
        return (string.Join("; ", Cookies(after).Append(csrfCookie).DistinctBy(c => c.Split('=')[0])), await CsrfAsync(after));
    }

    private static IEnumerable<string> Cookies(HttpResponseMessage response) => response.Headers.TryGetValues("Set-Cookie", out var all) ? all.Select(c => c.Split(';')[0]) : [];

    private static async Task<string> CsrfAsync(HttpResponseMessage response) => (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("csrfToken").GetString()!;
}

/// <summary>
/// The requester does not get the governance result of a run any more; the server still records all of it with the conversation. Tests about governance and its audit look at that
/// record: this puts it next to the fields that the requester got. What a requester gets is tested with the plain answer, in RoleVisibilityTests.
/// </summary>
internal static class RecordedRun
{
    public static async Task<JsonElement> WithAsync(IServiceProvider services, JsonElement answer)
    {
        if (answer.ValueKind != JsonValueKind.Object || !answer.TryGetProperty("runId", out var runId))
        {
            return answer;
        }

        using var scope = services.CreateScope();
        var conversation = answer.GetProperty("conversationId").GetString();
        var id = runId.GetString()!;
        var saved = await scope.ServiceProvider.GetRequiredService<ProcurementDbContext>().ChatMessages.AsNoTracking()
            .Where(m => m.ConversationId == conversation && m.RunResponseJson != null && m.RunResponseJson.Contains(id)).Select(m => m.RunResponseJson).SingleAsync();
        var both = JsonNode.Parse(answer.GetRawText())!.AsObject();
        var recorded = JsonNode.Parse(saved!)!.AsObject();
        foreach (var name in new[] { "governance", "organisationalBudget", "warnings" })
        {
            both[name] = recorded[name]?.DeepClone();
        }

        return JsonSerializer.SerializeToElement(both);
    }
}
