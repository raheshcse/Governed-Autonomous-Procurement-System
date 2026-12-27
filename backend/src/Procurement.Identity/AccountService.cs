using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Procurement.Identity;

/// <summary>An account operation that was refused. <see cref="Exception.Message"/> is safe to show and never holds a password.</summary>
public sealed class AccountRefusedException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>
/// Everything that is done TO an account by an administrator (API) or an operator (command line). There is no self-registration.
/// Each change is saved together with its security event. Whatever changes what a person may do also ends that person's sessions.
/// </summary>
public sealed class AccountService(HumanIdentityDbContext db, UserManager<HumanUser> users, SecurityEventLog events, SignInGuard guard, TimeProvider clock)
{
    public async Task<HumanUser> RequireAsync(string emailOrId) =>
        (HumanUserStore.IsReadableText(emailOrId) ? await users.FindByEmailAsync(emailOrId) ?? await users.FindByIdAsync(emailOrId) : null)
        ?? throw new AccountRefusedException("ACCOUNT_NOT_FOUND", "There is no such account.");

    /// <summary>Makes an account without a password. Nobody can sign in to it until an operator has set one.</summary>
    public async Task<HumanUser> CreateAsync(string email, string? role)
    {
        email = email.Trim();
        var approved = role is null ? null : RequireRole(role);
        if (!HumanUserStore.IsReadableText(email))
        {
            throw new AccountRefusedException("InvalidEmail", "This is not an e-mail address.");
        }

        if (await users.FindByEmailAsync(email) is not null)
        {
            throw new AccountRefusedException("ACCOUNT_EXISTS", "This account exists already.");
        }

        var user = new HumanUser { UserName = email, Email = email, Role = approved, CreatedAtUtc = clock.GetUtcNow().UtcDateTime };
        events.Add(SecurityEventTypes.AccountCreated, user.Id);
        if (approved is not null)
        {
            events.Add(SecurityEventTypes.RoleAssigned, user.Id, approved);
        }

        var result = await users.CreateAsync(user); // checks the address first and saves only when it is acceptable
        if (!result.Succeeded)
        {
            events.Forget();
            Must(result);
        }

        return user;
    }

    /// <summary>Sets or resets a password. Ends all sessions and a lockout. The second factor stays as it is.</summary>
    public async Task SetPasswordAsync(HumanUser user, string password, bool requireChange)
    {
        await CheckPasswordAsync(user, password);
        await ReplacePasswordAsync(user, password, SecurityEventTypes.PasswordReset, requireChange);
    }

    /// <summary>The rules only, before anything is changed.</summary>
    public async Task CheckPasswordAsync(HumanUser user, string password)
    {
        var errors = new List<IdentityError>();
        foreach (var rule in users.PasswordValidators)
        {
            errors.AddRange((await rule.ValidateAsync(users, user, password)).Errors);
        }

        if (errors.Count > 0)
        {
            throw new AccountRefusedException("PASSWORD_NOT_ACCEPTED", string.Join(" ", errors.Select(e => e.Description)));
        }
    }

    internal async Task ReplacePasswordAsync(HumanUser user, string password, string eventType, bool requireChange)
    {
        user.PasswordHash = users.PasswordHasher.HashPassword(user, password);
        user.PasswordChangeRequired = requireChange;
        (user.AccessFailedCount, user.LockoutEnd) = (0, null);
        await guard.ClearAsync(SignInGuard.AccountKey(user.NormalizedEmail!));
        events.Add(eventType, user.Id);
        await SaveAndEndSessionsAsync(user);
    }

    /// <summary>Gives the account this role instead of any other. Scopes belong to a role, so they are removed with it.</summary>
    public async Task SetRoleAsync(HumanUser user, string? role)
    {
        var approved = role is null ? null : RequireRole(role);
        if (user.Role == approved)
        {
            return;
        }

        if (user.Role is not null)
        {
            events.Add(SecurityEventTypes.RoleRemoved, user.Id, user.Role);
        }

        if (approved is not null)
        {
            events.Add(SecurityEventTypes.RoleAssigned, user.Id, approved);
        }

        foreach (var grant in await db.AccessGrants.Where(g => g.UserId == user.Id).ToListAsync())
        {
            events.Add(SecurityEventTypes.ScopeRemoved, user.Id, Describe(grant));
            db.AccessGrants.Remove(grant);
        }

        user.Role = approved;
        await SaveAndEndSessionsAsync(user);
    }

    public async Task SetDisabledAsync(HumanUser user, bool disabled)
    {
        if (user.IsDisabled == disabled)
        {
            return;
        }

        user.IsDisabled = disabled;
        events.Add(disabled ? SecurityEventTypes.AccountDisabled : SecurityEventTypes.AccountEnabled, user.Id);
        await SaveAndEndSessionsAsync(user);
    }

    public async Task UnlockAsync(HumanUser user)
    {
        (user.AccessFailedCount, user.LockoutEnd) = (0, null);
        await guard.ClearAsync(SignInGuard.AccountKey(user.NormalizedEmail!));
        events.Add(SecurityEventTypes.AccountUnlocked, user.Id);
        Must(await users.UpdateAsync(user));
    }

    /// <summary>Removes authenticator data that was saved while sign-in still asked for a second factor, and ends the sessions. Sign-in does not use that data any more.</summary>
    public async Task ResetSecondFactorAsync(HumanUser user)
    {
        (user.TwoFactorEnabled, user.UsedCodeHashes) = (false, null);
        db.UserTokens.RemoveRange(await db.UserTokens.Where(t => t.UserId == user.Id).ToListAsync()); // the authenticator secret
        db.RecoveryCodes.RemoveRange(await db.RecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync());
        events.Add(SecurityEventTypes.SecondFactorReset, user.Id);
        await SaveAndEndSessionsAsync(user);
    }

    public async Task RevokeSessionsAsync(HumanUser user)
    {
        events.Add(SecurityEventTypes.SessionsRevoked, user.Id);
        await SaveAndEndSessionsAsync(user);
    }

    /// <summary>A new security stamp makes every session of this person invalid, in the same save as the change itself.</summary>
    internal async Task SaveAndEndSessionsAsync(HumanUser user)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        foreach (var session in await db.Sessions.Where(s => s.UserId == user.Id && s.RevokedAtUtc == null).ToListAsync())
        {
            session.RevokedAtUtc = now;
        }

        Must(await users.UpdateSecurityStampAsync(user));
    }

    // ---------- scopes ----------

    public Task<List<AccessGrant>> GrantsAsync(HumanUser user) => db.AccessGrants.AsNoTracking().Where(g => g.UserId == user.Id && g.Role == user.Role).OrderBy(g => g.Id).ToListAsync();

    /// <summary>Says where the account's role applies. An existing scope for the same place is replaced.</summary>
    public async Task GrantAsync(HumanUser user, string department, string costCentre, long? maxTransactionCents)
    {
        (department, costCentre) = (department.Trim(), costCentre.Trim().ToUpperInvariant());
        if (user.Role is null or HumanRoles.Administrator)
        {
            throw new AccountRefusedException("SCOPE_NOT_FOR_ROLE", "Only a Requester, Approver or Auditor can have a procurement scope.");
        }

        if (department.Length is 0 or > 200 || costCentre.Length is 0 or > 64)
        {
            throw new AccountRefusedException("SCOPE_INCOMPLETE", "Department and cost centre are needed.");
        }

        if (department == AccessGrant.Any && (user.Role != HumanRoles.Auditor || costCentre != AccessGrant.Any))
        {
            throw new AccountRefusedException("SCOPE_TOO_WIDE", "Only an Auditor can have a scope for all departments. Name the department.");
        }

        if (user.Role == HumanRoles.Approver ? maxTransactionCents is not > 0 : maxTransactionCents is not null)
        {
            throw new AccountRefusedException("SCOPE_LIMIT", "An Approver needs a transaction limit above zero. No other role has one.");
        }

        var existing = (await db.AccessGrants.Where(g => g.UserId == user.Id && g.Role == user.Role).ToListAsync())
            .SingleOrDefault(g => Same(g.Department, department) && Same(g.CostCentreCode, costCentre));
        if (existing is null)
        {
            db.AccessGrants.Add(existing = new AccessGrant { UserId = user.Id, Role = user.Role, Department = department, CostCentreCode = costCentre });
        }

        existing.MaxTransactionCents = maxTransactionCents;
        events.Add(SecurityEventTypes.ScopeGranted, user.Id, Describe(existing));
        await db.SaveChangesAsync();
    }

    public async Task RemoveGrantAsync(HumanUser user, string department, string costCentre)
    {
        var grant = (await db.AccessGrants.Where(g => g.UserId == user.Id).ToListAsync()).SingleOrDefault(g => Same(g.Department, department.Trim()) && Same(g.CostCentreCode, costCentre.Trim()))
            ?? throw new AccountRefusedException("SCOPE_NOT_FOUND", "There is no such scope.");
        events.Add(SecurityEventTypes.ScopeRemoved, user.Id, Describe(grant));
        db.AccessGrants.Remove(grant);
        await db.SaveChangesAsync();
    }

    internal static bool Same(string a, string b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private static string Describe(AccessGrant g) => $"{g.Role} {g.Department}/{g.CostCentreCode}{(g.MaxTransactionCents is { } limit ? $" up to {limit} cents" : string.Empty)}";

    private static string RequireRole(string role) => HumanRoles.Find(role) ?? throw new AccountRefusedException("ROLE_UNKNOWN", $"The roles are {string.Join(", ", HumanRoles.All)}.");

    internal static void Must(IdentityResult result)
    {
        if (!result.Succeeded)
        {
            throw new AccountRefusedException(result.Errors.First().Code, string.Join(" ", result.Errors.Select(e => e.Description)));
        }
    }
}
