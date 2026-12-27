using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Procurement.Api.Identity;
using Procurement.Identity;
using System.Security.Claims;

namespace Procurement.Api.Controllers;

/// <summary>Sign in with email and password, own password, sign out. There is no registration and no "forgot password": an operator sets passwords with Procurement.IdentityAdmin.</summary>
[ApiController]
[Route("api/auth")]
[RequestSizeLimit(16 * 1024)]
public sealed class AuthController(SignInService signIn, AccountService accounts, UserManager<HumanUser> users, IAntiforgery antiforgery, KnownDevices devices) : ControllerBase
{
    public sealed record SignInBody(string? Email, string? Password);

    public sealed record ChangePasswordBody(string? CurrentPassword, string? NewPassword);

    public sealed record ScopeDto(string Department, string CostCentreCode, long? MaxTransactionCents);

    public sealed record UserDto(string Id, string Email, string Role, IReadOnlyList<ScopeDto> Scopes);

    /// <summary>What the browser may know. <c>Stage</c> is "SignedOut" or a session stage; the user is only named when the sign-in is complete.</summary>
    public sealed record SessionDto(string Stage, UserDto? User, string CsrfToken);

    private string? Token => User.FindFirstValue(HumanClaims.Token);

    [HttpGet("session")]
    [AllowAnonymous]
    public Task<SessionDto> Session() => DescribeAsync();

    [HttpPost("login")]
    [AllowAnonymous]
    [EnableRateLimiting(HumanSessionSetup.SignInLimiter)]
    public async Task<ActionResult<SessionDto>> Login(SignInBody body)
    {
        StartedSession? started;
        try
        {
            started = await signIn.SignInAsync(body.Email, body.Password, devices.Source(HttpContext));
        }
        catch (AccountRefusedException)
        {
            started = null; // the account was changed at the same moment. The same answer as for every other refusal
        }

        return await ContinueAsync(started, "SIGN_IN_FAILED", "The email address or password is not correct, or the account cannot be used.");
    }

    [HttpPost("logout")]
    [Authorize(Policies.AnySession)]
    public async Task<SessionDto> Logout()
    {
        await signIn.EndAsync(Token, isSignOut: true); // first in the database: a copy of the cookie is worthless from here on
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        HttpContext.User = new ClaimsPrincipal(new ClaimsIdentity());
        return await DescribeAsync();
    }

    [HttpPost("password")]
    [Authorize(Policies.ChangePassword)]
    [EnableRateLimiting(HumanSessionSetup.SignInLimiter)]
    public Task<ActionResult<SessionDto>> ChangePassword(ChangePasswordBody body) => RefusableAsync<SessionDto>(async () =>
        await ContinueAsync(await signIn.ChangePasswordAsync(await MeAsync(), Token, body.CurrentPassword, body.NewPassword), "PASSWORD_WRONG", "The current password is not correct."));

    // ---------- helpers ----------

    private async Task<HumanUser> MeAsync() => (await users.FindByIdAsync(User.UserId()!))!;

    private ObjectResult Refuse(string code, string text) => Problem(title: code, detail: text, statusCode: StatusCodes.Status401Unauthorized, extensions: new Dictionary<string, object?> { ["code"] = code });

    private async Task<ActionResult<T>> RefusableAsync<T>(Func<Task<ActionResult<T>>> work)
    {
        try
        {
            return await work();
        }
        catch (SessionEndedException)
        {
            await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
            return Refuse("SIGN_IN_REQUIRED", "Please sign in.");
        }
        catch (AccountRefusedException ex)
        {
            return Problem(title: ex.Code, detail: ex.Message, statusCode: StatusCodes.Status400BadRequest, extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
        }
    }

    private async Task<ActionResult<SessionDto>> ContinueAsync(StartedSession? started, string code, string text)
    {
        if (started is null)
        {
            return Refuse(code, text);
        }

        await SetCookieAsync(started);
        return await DescribeAsync();
    }

    /// <summary>A new session replaces the one this browser had.</summary>
    private async Task SetCookieAsync(StartedSession started)
    {
        await signIn.EndAsync(Token, isSignOut: false);
        var principal = SignInService.Principal(started.User, started.Stage, started.Token);
        await HttpContext.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, principal, new AuthenticationProperties { IsPersistent = false });
        HttpContext.User = principal; // so that the new CSRF token belongs to the new session's user
        if (started.Stage == SessionStage.Full)
        {
            devices.Remember(HttpContext, started.User);
        }
    }

    private async Task<SessionDto> DescribeAsync()
    {
        var csrf = antiforgery.GetAndStoreTokens(HttpContext).RequestToken!;
        if (!User.IsHuman())
        {
            return new SessionDto("SignedOut", null, csrf);
        }

        if (!User.IsFullySignedInHuman())
        {
            return new SessionDto(User.FindFirstValue(HumanClaims.Stage)!, null, csrf);
        }

        var me = await MeAsync();
        var scopes = (await accounts.GrantsAsync(me)).Select(g => new ScopeDto(g.Department, g.CostCentreCode, g.MaxTransactionCents)).ToList();
        return new SessionDto(nameof(SessionStage.Full), new UserDto(me.Id, me.Email!, me.Role!, scopes), csrf);
    }
}
