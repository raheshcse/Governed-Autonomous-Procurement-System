using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Procurement.Api.Agent;
using Procurement.Api.Tests.Agent;
using Procurement.Identity;

namespace Procurement.Api.Tests.Identity;

/// <summary>The real application with its own throw-away files and a clock that a test can move. Every password is random. Every log line is kept.</summary>
internal sealed class IdentityWorld : WebApplicationFactory<Program>
{
    public string Folder { get; init; } = Directory.CreateTempSubdirectory("identity-test-").FullName;

    /// <summary>For a second application on the same folder: the first one removes the files.</summary>
    public bool SharesFolder { get; init; }

    public Dictionary<string, string?> Settings { get; } = new() { ["Identity:SignInAttemptsPerMinute"] = "10000" };

    public MovableClock Clock { get; } = new();

    /// <summary>Further service changes a test wants to make.</summary>
    public List<Action<IServiceCollection>> ServiceChanges { get; } = [];

    public List<string> Logs { get; } = [];

    /// <summary>The password of every account made by <see cref="AddAsync"/>.</summary>
    public Dictionary<string, string> Passwords { get; } = [];

    public string IdentityPath => Path.Combine(Folder, "procurement.identity.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(new Dictionary<string, string?>(Settings)
        {
            ["ConnectionStrings:Procurement"] = $"Data Source={Path.Combine(Folder, "procurement.db")};Pooling=False",
        }));
        builder.ConfigureLogging(l => l.SetMinimumLevel(LogLevel.Trace).AddProvider(new Keeper(Logs)));
        builder.ConfigureTestServices(s =>
        {
            s.AddSingleton<TimeProvider>(Clock);
            s.AddSingleton<IStartupFilter, TestAddress>();
            foreach (var d in s.Where(d => d.ServiceType == typeof(IProcurementModel)).ToList())
            {
                s.Remove(d);
            }

            s.AddSingleton<IProcurementModel>(Model);
            ServiceChanges.ForEach(change => change(s));
        });
    }

    public ScriptedModel Model { get; } = new() { Normalize = _ => new NormalizedRequestDraft { ItemDescription = "stapler", Quantity = 1 } };

    public async Task<T> WithAsync<T>(Func<IServiceProvider, Task<T>> work)
    {
        using var scope = Services.CreateScope();
        return await work(scope.ServiceProvider);
    }

    /// <summary>What an operator would do to an account.</summary>
    public Task OperateAsync(string email, Func<AccountService, HumanUser, Task> work) => WithAsync(async s =>
    {
        var accounts = s.GetRequiredService<AccountService>();
        await work(accounts, await accounts.RequireAsync(email));
        return true;
    });

    public Task<T> DbAsync<T>(Func<HumanIdentityDbContext, Task<T>> work) => WithAsync(s => work(s.GetRequiredService<HumanIdentityDbContext>()));

    public Task<HumanUser> UserAsync(string email) => DbAsync(db => db.Users.AsNoTracking().SingleAsync(u => u.Email == email));

    public async Task<string[]> EventsAsync(string? email = null)
    {
        var id = email is null ? null : (await UserAsync(email)).Id;
        return await DbAsync(db => db.SecurityEvents.AsNoTracking().Where(e => id == null || e.UserId == id).OrderBy(e => e.Id).Select(e => e.Type + (e.Detail == null ? "" : ":" + e.Detail)).ToArrayAsync());
    }

    public async Task<string> AddAsync(string role, string? email = null, params (string Department, string CostCentre, long? Limit)[] scopes)
    {
        email ??= $"{role.ToLowerInvariant()}@example.test";
        Passwords[email] = TestSignIn.NewPassword();
        await WithAsync(async s =>
        {
            var accounts = s.GetRequiredService<AccountService>();
            var user = await accounts.CreateAsync(email, role);
            await accounts.SetPasswordAsync(user, Passwords[email], false);
            foreach (var (department, costCentre, limit) in scopes)
            {
                await accounts.GrantAsync(user, department, costCentre, limit);
            }

            return true;
        });
        return email;
    }

    public Browser Open() => new(this, CreateClient(new WebApplicationFactoryClientOptions { BaseAddress = new Uri("https://localhost"), AllowAutoRedirect = false }));

    /// <summary>A person who is completely signed in: email address and password.</summary>
    public async Task<Browser> SignedInAsync(string role, string? email = null, params (string Department, string CostCentre, long? Limit)[] scopes)
    {
        var name = await AddAsync(role, email, scopes);
        var browser = Open();
        Assert.Equal("Full", await browser.SignInAsync(name));
        return browser;
    }

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        try
        {
            if (disposing && !SharesFolder && Directory.Exists(Folder))
            {
                Directory.Delete(Folder, true);
            }
        }
        catch (IOException)
        {
            // A leftover temp folder is harmless.
        }
    }

    public const string AddressHeader = "X-Test-Address";

    /// <summary>The test server has no network, so a test says where a request comes from. Only the tests have this.</summary>
    private sealed class TestAddress : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((http, following) =>
            {
                if (http.Request.Headers.TryGetValue(AddressHeader, out var address))
                {
                    http.Connection.RemoteIpAddress = IPAddress.Parse(address.ToString());
                }

                return following(http);
            });
            next(app);
        };
    }

    internal sealed class MovableClock : TimeProvider
    {
        public TimeSpan Ahead { get; set; }

        public override DateTimeOffset GetUtcNow() => System.GetUtcNow() + Ahead;
    }

    private sealed class Keeper(List<string> lines) : ILoggerProvider, ILogger
    {
        public ILogger CreateLogger(string categoryName) => this;

        public void Dispose()
        {
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (lines)
            {
                lines.Add(eventId.Id + " " + formatter(state, exception) + exception);
            }
        }
    }
}

/// <summary>One browser: it keeps cookies and sends the CSRF token, as the real page does.</summary>
internal sealed class Browser(IdentityWorld world, HttpClient http) : IDisposable
{
    public string Csrf { get; set; } = string.Empty;

    public HttpClient Http => http;

    /// <summary>The network address that the server sees for this browser. Not set: none, as usual in the test server.</summary>
    public string? Address
    {
        set
        {
            http.DefaultRequestHeaders.Remove(IdentityWorld.AddressHeader);
            if (value is not null)
            {
                http.DefaultRequestHeaders.Add(IdentityWorld.AddressHeader, value);
            }
        }
    }

    /// <summary>The last Set-Cookie values, for the tests about cookies.</summary>
    public string[] SetCookies { get; private set; } = [];

    /// <summary>Everything the server ever sent to this browser.</summary>
    public List<string> Received { get; } = [];

    public async Task<(HttpStatusCode Status, JsonElement Json)> SendAsync(HttpMethod method, string path, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (method != HttpMethod.Get)
        {
            request.Content = JsonContent.Create(body ?? new { });
            request.Headers.Add("X-CSRF-Token", Csrf);
        }

        using var response = await http.SendAsync(request);
        SetCookies = response.Headers.TryGetValues("Set-Cookie", out var set) ? set.ToArray() : [];
        var text = await response.Content.ReadAsStringAsync();
        Received.Add(text);
        var json = text.Length == 0 ? default : JsonDocument.Parse(text).RootElement.Clone();
        var session = json.ValueKind == JsonValueKind.Object && json.TryGetProperty("session", out var inner) ? inner : json;
        if (session.ValueKind == JsonValueKind.Object && session.TryGetProperty("csrfToken", out var token))
        {
            Csrf = token.GetString()!;
        }

        return (response.StatusCode, json);
    }

    public Task<(HttpStatusCode Status, JsonElement Json)> GetAsync(string path) => SendAsync(HttpMethod.Get, path);

    public Task<(HttpStatusCode Status, JsonElement Json)> PostAsync(string path, object? body = null) => SendAsync(HttpMethod.Post, path, body);

    public async Task<HttpStatusCode> StatusAsync(string path) => (await GetAsync(path)).Status;

    public async Task<string> StageAsync() => (await GetAsync("/api/auth/session")).Json.GetProperty("stage").GetString()!;

    public async Task<(HttpStatusCode Status, JsonElement Json)> TryAsync(string email, string password)
    {
        await StageAsync();
        return await PostAsync("/api/auth/login", new { email, password });
    }

    /// <summary>The stage that was reached.</summary>
    public async Task<string> SignInAsync(string email)
    {
        var (status, json) = await TryAsync(email, world.Passwords[email]);
        Assert.True(status == HttpStatusCode.OK, json.ToString());
        return json.GetProperty("stage").GetString()!;
    }

    public void Dispose() => http.Dispose();
}
