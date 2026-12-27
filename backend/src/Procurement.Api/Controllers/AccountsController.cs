using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Procurement.Identity;

namespace Procurement.Api.Controllers;

/// <summary>
/// Accounts for the Administrator: list, create, role, scope, status, unlock, sessions. No password goes through here: passwords are set with the operator tool only.
/// Nobody can change the own account here. So an Administrator cannot make himself an Approver, and the last Administrator cannot lock everybody out.
/// </summary>
[ApiController]
[Route("api/admin/accounts")]
[Authorize(Policies.ManageAccounts)]
[RequestSizeLimit(16 * 1024)]
public sealed class AccountsController(AccountService accounts, HumanIdentityDbContext db, SignInGuard guard, TimeProvider clock) : ControllerBase
{
    public sealed record CreateBody(string Email, string Role);

    public sealed record RoleBody(string? Role);

    public sealed record ScopeBody(string Department, string CostCentreCode, long? MaxTransactionCents);

    public sealed record AccountDto(string Id, string Email, string? Role, string Status, bool PasswordSet, DateTime? LastSignInAtUtc, bool IsMe, IReadOnlyList<AuthController.ScopeDto> Scopes);

    [HttpGet]
    public async Task<IReadOnlyList<AccountDto>> List()
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var grants = (await db.AccessGrants.AsNoTracking().ToListAsync()).ToLookup(g => (g.UserId, g.Role));
        var list = new List<AccountDto>();
        foreach (var u in await db.Users.AsNoTracking().OrderBy(u => u.NormalizedEmail).ToListAsync())
        {
            var status = u.IsDisabled ? "Disabled" : u.IsLockedOut(now) ? "LockedOut" : u.PasswordHash is null ? "NoPassword"
                : await guard.NewDevicesPausedAsync(SignInGuard.AccountKey(u.NormalizedEmail!)) ? "SignInPaused" : "Active";
            list.Add(new AccountDto(u.Id, u.Email!, u.Role, status, u.PasswordHash is not null, u.LastSignInAtUtc, u.Id == User.UserId(),
                grants[(u.Id, u.Role ?? string.Empty)].Select(g => new AuthController.ScopeDto(g.Department, g.CostCentreCode, g.MaxTransactionCents)).ToList()));
        }

        return list;
    }

    [HttpPost]
    public Task<IActionResult> Create(CreateBody body) => RunAsync(async () =>
    {
        await accounts.CreateAsync(body.Email, body.Role ?? throw new AccountRefusedException("ROLE_UNKNOWN", "Choose a role."));
    });

    [HttpPut("{id}/role")]
    public Task<IActionResult> SetRole(string id, RoleBody body) => ChangeAsync(id, user => accounts.SetRoleAsync(user, string.IsNullOrWhiteSpace(body.Role) ? null : body.Role));

    [HttpPost("{id}/scopes")]
    public Task<IActionResult> Grant(string id, ScopeBody body) => ChangeAsync(id, user => accounts.GrantAsync(user, body.Department, body.CostCentreCode, body.MaxTransactionCents));

    [HttpPost("{id}/scopes/remove")]
    public Task<IActionResult> RemoveGrant(string id, ScopeBody body) => ChangeAsync(id, user => accounts.RemoveGrantAsync(user, body.Department, body.CostCentreCode));

    [HttpPost("{id}/disable")]
    public Task<IActionResult> Disable(string id) => ChangeAsync(id, user => accounts.SetDisabledAsync(user, true));

    [HttpPost("{id}/enable")]
    public Task<IActionResult> Enable(string id) => ChangeAsync(id, user => accounts.SetDisabledAsync(user, false));

    [HttpPost("{id}/unlock")]
    public Task<IActionResult> Unlock(string id) => ChangeAsync(id, accounts.UnlockAsync);

    [HttpPost("{id}/end-sessions")]
    public Task<IActionResult> EndSessions(string id) => ChangeAsync(id, accounts.RevokeSessionsAsync);

    private Task<IActionResult> ChangeAsync(string id, Func<HumanUser, Task> change) => RunAsync(async () =>
    {
        var user = await accounts.RequireAsync(id);
        if (user.Id == User.UserId())
        {
            throw new AccountRefusedException("NOT_YOUR_OWN_ACCOUNT", "You cannot change your own account here. Another administrator or the operator tool can.");
        }

        await change(user);
    });

    private async Task<IActionResult> RunAsync(Func<Task> work)
    {
        try
        {
            await work();
            return NoContent();
        }
        catch (AccountRefusedException ex)
        {
            var status = ex.Code switch { "ACCOUNT_NOT_FOUND" => 404, "NOT_YOUR_OWN_ACCOUNT" => 403, _ => 400 };
            return Problem(title: ex.Code, detail: ex.Message, statusCode: status, extensions: new Dictionary<string, object?> { ["code"] = ex.Code });
        }
    }
}
