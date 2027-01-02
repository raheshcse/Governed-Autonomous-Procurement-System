using System.Net;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Procurement.Api.Agent;
using Procurement.Identity;

namespace Procurement.Api.Identity;

/// <summary>
/// Phase 10: who is calling, and what may that person do. Three layers, all on the server:
/// 1. the cookie, checked against the session table on every request;
/// 2. a policy on every endpoint (an endpoint without one needs a completely signed-in human);
/// 3. a CSRF token, bound to the session, on every request that changes something.
///
/// A later OpenID Connect sign-in replaces only the password step: it finds the local account by the provider's issuer and subject (never by e-mail address alone) and calls the same session start. Sessions, roles, scopes and policies stay as they are.
/// </summary>
public static class HumanSessionSetup
{
    public const string SessionCookie = "__Host-procurement-session";
    public const string CsrfCookie = "__Host-procurement-csrf";
    public const string CsrfHeader = "X-CSRF-Token";
    public const string SignInLimiter = "sign-in";
    public const string AssistantLimiter = "assistant";
    public const string AssistantLimitKey = "ProcurementAgent:RequestsPerMinutePerUser";
    public const string SignInLimitKey = "Identity:SignInAttemptsPerMinute";
    public const string TrustedProxiesKey = "Identity:TrustedProxies";

    public static IServiceCollection AddHumanSessions(this IServiceCollection services)
    {
        services.AddHumanAccounts(sp => ConnectionString(sp.GetRequiredService<IConfiguration>()));
        services.AddSingleton(sp =>
        {
            var options = new SignInOptions();
            sp.GetRequiredService<IConfiguration>().GetSection(SignInOptions.SectionName).Bind(options);
            if (options.IdleLimit <= TimeSpan.Zero || options.AbsoluteLimit <= TimeSpan.Zero || options.AbsoluteLimit > TimeSpan.FromDays(1) || options.UnfinishedLimit <= TimeSpan.Zero || options.UnfinishedLimit > TimeSpan.FromHours(1) || options.RefusedSignInMinimum < TimeSpan.Zero || options.RefusedSignInMinimum > TimeSpan.FromSeconds(5))
            {
                throw new InvalidOperationException($"The times in {SignInOptions.SectionName} are not acceptable.");
            }

            return options;
        });

        services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme).AddCookie(o =>
        {
            o.Cookie.Name = SessionCookie; // the prefix makes browsers insist on Secure, on this exact host and on the path "/"
            o.Cookie.HttpOnly = true;
            o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
            o.Cookie.SameSite = SameSiteMode.Strict;
            o.Cookie.Path = "/";
            o.ExpireTimeSpan = TimeSpan.FromDays(1); // the limits that count are in the session table
            o.SlidingExpiration = false;
            o.Events.OnValidatePrincipal = ValidateAsync;
            o.Events.OnRedirectToLogin = c => Answer(c.Response, StatusCodes.Status401Unauthorized);
            o.Events.OnRedirectToAccessDenied = c => Answer(c.Response, StatusCodes.Status403Forbidden);
        });
        services.AddAuthorization(o => o.AddProcurementPolicies());
        services.AddScoped<IAuthorizationHandler, ProcurementAuthorizationHandler>();
        services.AddSingleton<IAuthorizationMiddlewareResultHandler, DeniedAccessRecorder>();

        services.AddSingleton<KnownDevices>();
        services.AddAntiforgery(o =>
        {
            o.HeaderName = CsrfHeader;
            o.SuppressReadingTokenFromFormBody = true;
            o.Cookie = new AlwaysSecureCookie { Name = CsrfCookie, HttpOnly = true, SameSite = SameSiteMode.Strict, Path = "/", SecurePolicy = CookieSecurePolicy.SameAsRequest, IsEssential = true };
        });
        services.AddSingleton<IAntiforgeryAdditionalDataProvider, SessionBoundToken>();
        services.AddRateLimiter(o =>
        {
            o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
            o.OnRejected = (context, _) => new ValueTask(Answer(context.HttpContext.Response, StatusCodes.Status429TooManyRequests, "TOO_MANY_REQUESTS"));
            // The assistant calls a paid model: a signed-in person, or a script with that person's session, may not send without end.
            o.AddPolicy(AssistantLimiter, http => RateLimitPartition.GetFixedWindowLimiter(
                http.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, http.RequestServices.GetRequiredService<IConfiguration>().GetValue(AssistantLimitKey, 20)), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
            o.AddPolicy(SignInLimiter, http => RateLimitPartition.GetFixedWindowLimiter(
                http.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = Math.Max(1, http.RequestServices.GetRequiredService<IConfiguration>().GetValue(SignInLimitKey, 20)), Window = TimeSpan.FromMinutes(1), QueueLimit = 0 }));
        });

        // A half-finished request belongs to the person who started it. Knowing or guessing its id is not enough.
        services.AddSingleton<InMemoryConversationContextStore>();
        services.AddSingleton<IConversationContextStore, PersonalConversationStore>();
        return services;
    }

    public static string ConnectionString(IConfiguration configuration) =>
        IdentityDatabaseLocation.Resolve(configuration.GetConnectionString(IdentityDatabaseLocation.ConnectionStringName), configuration.GetConnectionString("Procurement"));

    /// <summary>Makes or updates the accounts' tables, with the same switch as the other databases. A failure stops the start: without accounts nobody could be recognised.</summary>
    public static async Task InitialiseIdentityDatabaseAsync(this WebApplication app)
    {
        _ = app.Services.GetRequiredService<IOptions<KeyManagementOptions>>().Value; // a wrong key folder or certificate stops the start, not the first sign-in
        if (app.Configuration.GetValue("Startup:ApplyMigrations", true))
        {
            using var scope = app.Services.CreateScope();
            await IdentityDatabase.UpgradeAsync(scope.ServiceProvider.GetRequiredService<HumanIdentityDbContext>());
        }
    }

    public static void UseHumanSessions(this WebApplication app)
    {
        UseTrustedProxies(app); // first: the sign-in limit and the security events need the caller's own address
        app.Use((http, next) =>
        {
            if (http.Request.Path.StartsWithSegments("/api"))
            {
                http.Response.OnStarting(() =>
                {
                    // The API answers with data, never with a page: nothing of it may be shown in a frame, guessed to be a script, or run.
                    http.Response.Headers.XContentTypeOptions = "nosniff";
                    http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; frame-ancestors 'none'";
                    http.Response.Headers["Referrer-Policy"] = "no-referrer";
                    if (http.Response.Headers.CacheControl.Count == 0)
                    {
                        http.Response.Headers.CacheControl = "no-store"; // answers depend on who asks
                    }

                    return Task.CompletedTask;
                });
            }

            return next(http);
        });
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization(); // before the CSRF check, so an ended session is reported as "sign in", not as a bad token
        app.Use(CheckCsrfAsync);
        app.UseRateLimiter(); // after it: a request from another site, without the token, does not use up anybody's attempts
    }

    /// <summary>
    /// Behind a reverse proxy every request seems to come from the proxy. The X-Forwarded-For header is believed only when it arrives from an address listed in the settings;
    /// with nothing listed it is ignored, because anybody can write it.
    /// </summary>
    private static void UseTrustedProxies(WebApplication app)
    {
        var listed = app.Configuration.GetSection(TrustedProxiesKey).Get<string[]>() ?? [];
        if (listed.Length == 0)
        {
            return;
        }

        var options = new ForwardedHeadersOptions { ForwardedHeaders = ForwardedHeaders.XForwardedFor };
        options.KnownIPNetworks.Clear();
        options.KnownProxies.Clear();
        foreach (var address in listed)
        {
            options.KnownProxies.Add(IPAddress.TryParse(address, out var ip) ? ip : throw new InvalidOperationException($"{TrustedProxiesKey} must hold IP addresses."));
        }

        app.UseForwardedHeaders(options);
    }

    /// <summary>Puts the session into the CSRF token, so a token from an earlier session of the same person is refused.</summary>
    private sealed class SessionBoundToken : IAntiforgeryAdditionalDataProvider
    {
        public string GetAdditionalData(HttpContext context) =>
            context.User.FindFirstValue(HumanClaims.Token) is { } token ? Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token))) : string.Empty;

        public bool ValidateAdditionalData(HttpContext context, string additionalData) => string.Equals(additionalData, GetAdditionalData(context), StringComparison.Ordinal);
    }

    private static async Task ValidateAsync(CookieValidatePrincipalContext context)
    {
        var services = context.HttpContext.RequestServices;
        var token = context.Principal?.FindFirstValue(HumanClaims.Token);
        if (await services.GetRequiredService<SignInService>().FindSessionAsync(token) is not { } found)
        {
            context.RejectPrincipal();
            return;
        }

        services.GetRequiredService<ActingParty>().Id = found.User.Id;
        context.ReplacePrincipal(SignInService.Principal(found.User, found.Session.Stage, token!));
    }

    private static async Task CheckCsrfAsync(HttpContext http, RequestDelegate next)
    {
        var method = http.Request.Method;
        if (!HttpMethods.IsGet(method) && !HttpMethods.IsHead(method) && !HttpMethods.IsOptions(method))
        {
            try
            {
                await http.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(http);
            }
            catch (AntiforgeryValidationException)
            {
                await Answer(http.Response, StatusCodes.Status400BadRequest, "CSRF_TOKEN_INVALID");
                return;
            }
        }

        await next(http);
    }

    internal static Task Answer(HttpResponse response, int status, string? code = null)
    {
        code ??= status == StatusCodes.Status401Unauthorized ? "SIGN_IN_REQUIRED" : "NOT_ALLOWED";
        response.StatusCode = status;
        return response.WriteAsJsonAsync(new ProblemDetails { Status = status, Title = code, Detail = Text(code), Extensions = { ["code"] = code } }, (System.Text.Json.JsonSerializerOptions?)null, "application/problem+json");
    }

    private static string Text(string code) => code switch
    {
        "SIGN_IN_REQUIRED" => "Please sign in.",
        "CSRF_TOKEN_INVALID" => "The page is out of date. Please reload it.",
        "TOO_MANY_REQUESTS" => "Too many requests. Please wait a minute.",
        _ => "Your account is not allowed to do this.",
    };

    /// <summary>
    /// The anti-forgery service refuses to work over http when its cookie policy is "Always". Behind a proxy that does HTTPS, and on localhost, the request arrives as http. So the policy
    /// follows the request, and the attribute is set here in every case.
    /// </summary>
    private sealed class AlwaysSecureCookie : CookieBuilder
    {
        public override CookieOptions Build(HttpContext context, DateTimeOffset expiresFrom)
        {
            var options = base.Build(context, expiresFrom);
            options.Secure = true;
            return options;
        }
    }
}

/// <summary>Records when a signed-in person is refused. Requests without a session are not recorded: they say nothing about an account.</summary>
internal sealed class DeniedAccessRecorder : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler _default = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden)
        {
            // The route pattern, not the address: that could hold what somebody typed.
            await context.RecordDeniedAsync($"{context.Request.Method} {(context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText}");
        }

        await _default.HandleAsync(next, context, policy, authorizeResult);
    }
}

internal static class DeniedAccess
{
    /// <summary>The refusal stands, whether it can be recorded or not.</summary>
    public static async Task RecordDeniedAsync(this HttpContext http, string what)
    {
        try
        {
            await http.RequestServices.GetRequiredService<SecurityEventLog>().WriteAsync(SecurityEventTypes.AccessDenied, http.User.UserId(), what);
        }
        catch (Exception ex)
        {
            http.RequestServices.GetRequiredService<ILogger<DeniedAccessRecorder>>().LogError("A refused request could not be recorded ({ErrorType}).", ex.GetType().Name);
        }
    }
}

/// <summary>Keeps each person's half-finished requests apart. The agent does not know about it.</summary>
internal sealed class PersonalConversationStore(InMemoryConversationContextStore inner, IHttpContextAccessor http) : IConversationContextStore
{
    private string Key(string conversationId) => $"{http.HttpContext?.User.UserId() ?? "nobody"}|{conversationId}";

    public NormalizedRequest? Get(string conversationId, string industryCode) => inner.Get(Key(conversationId), industryCode);

    public void Save(string conversationId, string industryCode, NormalizedRequest request) => inner.Save(Key(conversationId), industryCode, request);

    public void Remove(string conversationId) => inner.Remove(Key(conversationId));
}
