using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Identity;

namespace Procurement.Api.Tests.Identity;

/// <summary>
/// Signs a test client in through the real sign-in endpoint, as a Requester for all cost centres of the two sample departments. Nothing is replaced or switched off for it. The tests of
/// Phases 2 to 9 use it, so they also show that those phases still work behind the login. The password is random and new each time.
/// </summary>
internal static class TestSignIn
{
    public const string Requester = "test.requester@example.test";

    private static readonly ConditionalWeakTable<IServiceProvider, Lazy<(string Cookie, string Csrf)>> Known = [];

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
