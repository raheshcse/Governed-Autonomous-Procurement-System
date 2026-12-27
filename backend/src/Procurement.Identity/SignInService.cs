using System.Diagnostics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace Procurement.Identity;

public sealed class SignInOptions
{
    public const string SectionName = "Identity:Session";

    /// <summary>A session ends after this time without a request.</summary>
    public TimeSpan IdleLimit { get; set; } = TimeSpan.FromMinutes(30);

    /// <summary>A session ends after this time in any case.</summary>
    public TimeSpan AbsoluteLimit { get; set; } = TimeSpan.FromHours(8);

    /// <summary>How long a sign-in may stay unfinished (a required new password is still missing).</summary>
    public TimeSpan UnfinishedLimit { get; set; } = TimeSpan.FromMinutes(10);

    /// <summary>A refused sign-in never answers faster than this, so the time does not show whether the address has an account.</summary>
    public TimeSpan RefusedSignInMinimum { get; set; } = TimeSpan.FromMilliseconds(500);
}

public static class HumanClaims
{
    /// <summary>The authentication type of every principal made here. Nothing else in the application makes one.</summary>
    public const string AuthenticationType = "HumanSession";

    public const string Actor = "actor";
    public const string Human = "human";
    public const string Stage = "stage";
    public const string Token = "session_token";
}

/// <summary>A new session. The token goes into the encrypted cookie and is not kept anywhere else.</summary>
public sealed record StartedSession(HumanUser User, SessionStage Stage, string Token);

/// <summary>The session of a request was ended while the request waited. Nothing was done for it.</summary>
public sealed class SessionEndedException : Exception;

/// <summary>
/// Signing in, finishing a sign-in, checking a session on every request, and signing out.
///
/// Rules: every refused sign-in gives the caller the same answer; the reason is only in the security events. Every step that gives more rights starts a NEW session and ends the old one, so a
/// session id that somebody planted or saw earlier is worthless. Attempts for one account are handled one after the other, so guessing in parallel does not get around the limits.
/// </summary>
public sealed class SignInService(HumanIdentityDbContext db, UserManager<HumanUser> users, AccountService accounts, SignInGuard guard, SecurityEventLog events, TimeProvider clock, SignInOptions options)
{
    /// <summary>The API is one process (see the architecture notes), so a lock in memory is enough. The concurrency stamp in the database is the second line.</summary>
    private static readonly SemaphoreSlim[] Turns = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    /// <summary>A real hash of a random password, made once. Checking against it takes as long as for a real account.</summary>
    private static string? _nobody;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>Null = refused. The caller must not be told why, and every refusal takes at least the same minimum time.</summary>
    public async Task<StartedSession?> SignInAsync(string? email, string? password, SignInSource? from = null)
    {
        var began = Stopwatch.GetTimestamp();
        var started = await AttemptAsync(email, password, from ?? new SignInSource());
        if (started is null && options.RefusedSignInMinimum - Stopwatch.GetElapsedTime(began) is { Ticks: > 0 } rest)
        {
            await Task.Delay(rest);
        }

        return started;
    }

    private async Task<StartedSession?> AttemptAsync(string? email, string? password, SignInSource from)
    {
        if (string.IsNullOrWhiteSpace(email) || email.Length > 256 || !HumanUserStore.IsReadableText(email) || string.IsNullOrEmpty(password) || password.Length > PasswordRules.MaxLength)
        {
            await events.WriteAsync(SecurityEventTypes.SignInFailed, null, "NOT_A_VALID_REQUEST");
            return null;
        }

        var normalized = users.NormalizeEmail(email.Trim())!;
        return await InTurnAsync(normalized, async () =>
        {
            var user = await users.FindByEmailAsync(email.Trim());
            var correct = await PasswordIsCorrectAsync(user, password); // always calculated, whatever the state of the account
            var knownDevice = user is not null && from.DeviceId is not null && from.DeviceUserId == user.Id && from.DevicePasswordMark == SignInGuard.PasswordMark(user.PasswordHash);
            var (account, source) = (SignInGuard.AccountKey(normalized), SignInGuard.SourceKey(from, knownDevice));
            if (await guard.RefusalAsync(account, source, knownDevice) is { } tooMany)
            {
                await events.WriteAsync(SecurityEventTypes.SignInFailed, user?.Id, tooMany); // not counted again, and even the right password waits
                return null;
            }

            var refusal = user is null ? "UNKNOWN_ACCOUNT" : user.PasswordHash is null ? "NO_PASSWORD_SET" : user.IsDisabled ? "ACCOUNT_DISABLED" : user.IsLockedOut(Now) ? "ACCOUNT_LOCKED" : !correct ? "WRONG_PASSWORD" : null;
            if (refusal is not null)
            {
                events.Add(SecurityEventTypes.SignInFailed, user?.Id, refusal);
                if (await guard.FailedAsync(account, source, knownDevice)) // the same for every kind of refusal and for unknown addresses
                {
                    await events.WriteAsync(SecurityEventTypes.SignInPaused, user?.Id, "NEW_DEVICES");
                }

                return null;
            }

            await guard.SucceededAsync(account, source);
            if (user!.Role is null)
            {
                await events.WriteAsync(SecurityEventTypes.SignInFailed, user.Id, "NO_ROLE");
                return null;
            }

            return await StartAsync(user); // email and password are the whole sign-in: there is no second factor
        });
    }

    private async Task<bool> PasswordIsCorrectAsync(HumanUser? user, string password)
    {
        if (user?.PasswordHash is null)
        {
            _nobody ??= users.PasswordHasher.HashPassword(new HumanUser(), Convert.ToHexString(RandomNumberGenerator.GetBytes(16)));
            users.PasswordHasher.VerifyHashedPassword(new HumanUser(), _nobody, password);
            return false;
        }

        return await users.CheckPasswordAsync(user, password);
    }

    private async Task CountFailureAsync(HumanUser user, string reason)
    {
        events.Add(SecurityEventTypes.SignInFailed, user.Id, reason);
        AccountService.Must(await users.AccessFailedAsync(user));
        if (user.IsLockedOut(Now))
        {
            await events.WriteAsync(SecurityEventTypes.AccountLockedOut, user.Id);
        }
    }

    // ---------- own password ----------

    /// <summary>Changes the own password. All sessions end; the answer is a new one. Null = the current password was wrong.</summary>
    public Task<StartedSession?> ChangePasswordAsync(HumanUser signedIn, string? token, string? current, string? next) => InTurnAsync(signedIn.NormalizedEmail!, async () =>
    {
        var user = await FreshAsync(signedIn, token);
        if (!await PasswordAgainAsync(user, current))
        {
            return null;
        }

        if (string.Equals(current, next, StringComparison.Ordinal))
        {
            throw new AccountRefusedException("PASSWORD_NOT_ACCEPTED", "The new password must be different.");
        }

        await accounts.CheckPasswordAsync(user, next ?? string.Empty);
        await accounts.ReplacePasswordAsync(user, next!, SecurityEventTypes.PasswordChanged, requireChange: false);
        return await StartAsync(user);
    });

    /// <summary>For sensitive steps: an open browser alone is not enough. Wrong answers count towards the lockout.</summary>
    private async Task<bool> PasswordAgainAsync(HumanUser user, string? password)
    {
        if (user.IsLockedOut(Now) || string.IsNullOrEmpty(password) || password.Length > PasswordRules.MaxLength)
        {
            return false;
        }

        if (await users.CheckPasswordAsync(user, password))
        {
            return true;
        }

        await CountFailureAsync(user, "WRONG_PASSWORD_AGAIN");
        return false;
    }

    // ---------- sessions ----------

    private async Task<StartedSession> StartAsync(HumanUser user)
    {
        var reached = user.PasswordChangeRequired ? SessionStage.PasswordChangeRequired : SessionStage.Full;
        var token = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var now = Now;
        if (reached == SessionStage.Full)
        {
            (user.LastSignInAtUtc, user.AccessFailedCount) = (now, 0);
            events.Add(SecurityEventTypes.SignedIn, user.Id, "PASSWORD", actor: user.Id);
        }

        db.Sessions.RemoveRange(await db.Sessions.Where(s => s.UserId == user.Id && s.ExpiresAtUtc < now.AddDays(-30)).ToListAsync());
        db.Sessions.Add(new UserSession
        {
            TokenHash = HumanUserStore.Hash(token), UserId = user.Id, Stage = reached, SecurityStamp = user.SecurityStamp!, CreatedAtUtc = now, LastSeenAtUtc = now,
            ExpiresAtUtc = now + (reached == SessionStage.Full ? options.AbsoluteLimit : options.UnfinishedLimit),
        });
        AccountService.Must(await users.UpdateAsync(user));
        return new StartedSession(user, reached, token);
    }

    /// <summary>Checks the token of a request against the database: the session itself, then the account. A lockout stops new sign-ins, not a running session: otherwise anybody could throw a person out by typing wrong passwords. Null = not signed in.</summary>
    public async Task<(HumanUser User, UserSession Session)?> FindSessionAsync(string? token)
    {
        if (string.IsNullOrEmpty(token))
        {
            return null;
        }

        var hash = HumanUserStore.Hash(token);
        var now = Now;
        var session = await db.Sessions.SingleOrDefaultAsync(s => s.TokenHash == hash);
        if (session is null)
        {
            return null;
        }

        var user = await db.Users.SingleOrDefaultAsync(u => u.Id == session.UserId);
        if (user is null || !IsStillGood(session, user))
        {
            return null;
        }

        if (now - session.LastSeenAtUtc > TimeSpan.FromMinutes(1)) // not on every request
        {
            await db.Sessions.Where(s => s.Id == session.Id).ExecuteUpdateAsync(s => s.SetProperty(x => x.LastSeenAtUtc, now));
        }

        return (user, session);
    }

    /// <summary>The identity of a request, made new from the database each time. A changed role or a revoked session therefore counts at once.</summary>
    public static ClaimsPrincipal Principal(HumanUser user, SessionStage stage, string token) => new(new ClaimsIdentity(
    [
        new Claim(ClaimTypes.NameIdentifier, user.Id), new Claim(ClaimTypes.Name, user.Email!), new Claim(ClaimTypes.Role, user.Role ?? string.Empty), new Claim(HumanClaims.Actor, HumanClaims.Human),
        new Claim(HumanClaims.Stage, stage.ToString()), new Claim(HumanClaims.Token, token),
    ], HumanClaims.AuthenticationType));

    /// <summary>Ends one session. Its cookie is useless from now on, also a copy of it.</summary>
    public async Task EndAsync(string? token, bool isSignOut)
    {
        var hash = HumanUserStore.Hash(token ?? string.Empty);
        if (await db.Sessions.SingleOrDefaultAsync(s => s.TokenHash == hash && s.RevokedAtUtc == null) is { } session)
        {
            session.RevokedAtUtc = Now;
            if (isSignOut)
            {
                events.Add(SecurityEventTypes.SignedOut, session.UserId, actor: session.UserId);
            }

            await db.SaveChangesAsync();
        }
    }

    /// <summary>
    /// The account as it is now, not as it was when the request began: another request may have been in front of this one. The session of the request is checked again too, or a password reset,
    /// "end sessions" or "disable" made in the meantime would be followed by a new, valid session. A change made after this check makes the save fail (concurrency stamp).
    /// </summary>
    private async Task<HumanUser> FreshAsync(HumanUser signedIn, string? token)
    {
        var user = await db.Users.SingleAsync(u => u.Id == signedIn.Id);
        await db.Entry(user).ReloadAsync();
        var hash = HumanUserStore.Hash(token ?? string.Empty);
        var session = await db.Sessions.AsNoTracking().SingleOrDefaultAsync(s => s.TokenHash == hash && s.UserId == user.Id);
        return session is not null && IsStillGood(session, user) ? user : throw new SessionEndedException();
    }

    private bool IsStillGood(UserSession session, HumanUser user) =>
        session.Stage is SessionStage.Full or SessionStage.PasswordChangeRequired // a half-finished second factor step of an earlier build counts for nothing
        && session.RevokedAtUtc is null && session.ExpiresAtUtc > Now && session.LastSeenAtUtc + options.IdleLimit > Now && !user.IsDisabled && user.Role is not null && user.PasswordHash is not null
        && CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(user.SecurityStamp!), Encoding.UTF8.GetBytes(session.SecurityStamp));

    private static async Task<T> InTurnAsync<T>(string account, Func<Task<T>> work)
    {
        var turn = Turns[(uint)string.GetHashCode(account, StringComparison.Ordinal) % Turns.Length];
        await turn.WaitAsync();
        try
        {
            return await work();
        }
        finally
        {
            turn.Release();
        }
    }
}
