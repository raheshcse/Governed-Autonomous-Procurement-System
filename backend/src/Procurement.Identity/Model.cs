using Microsoft.AspNetCore.Identity;

namespace Procurement.Identity;

/// <summary>The four approved human roles. An account has one of them or none. The AI agent is not a user and never has one.</summary>
public static class HumanRoles
{
    public const string Administrator = "Administrator";
    public const string Requester = "Requester";
    public const string Approver = "Approver";
    public const string Auditor = "Auditor";

    public static readonly IReadOnlyList<string> All = [Administrator, Requester, Approver, Auditor];

    /// <summary>The approved spelling, or null when it is not one of the four roles.</summary>
    public static string? Find(string? name) => All.FirstOrDefault(r => string.Equals(r, name?.Trim(), StringComparison.OrdinalIgnoreCase));
}

/// <summary>
/// A human account: the standard Identity user (the email address is also the user name) plus what this system needs. Password hash, security stamp, lockout and the
/// two-factor switch are the standard columns.
/// </summary>
public sealed class HumanUser : IdentityUser
{
    /// <summary>One role at most. That keeps an Auditor read-only and keeps the Administrator out of procurement by construction.</summary>
    public string? Role { get; set; }

    public bool IsDisabled { get; set; }

    public bool PasswordChangeRequired { get; set; }

    /// <summary>Not used since the second factor was removed from sign-in. Kept with the other second factor data, so that no migration and no loss of data is needed.</summary>
    public string? UsedCodeHashes { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime? LastSignInAtUtc { get; set; }

    public bool IsLockedOut(DateTime utcNow) => LockoutEnd > utcNow;
}

/// <summary>
/// Wrong passwords at the sign-in form, counted per account AND source, so that a stranger's guesses slow down the stranger and not the owner of the account.
/// The account is kept as a hash of the typed address, also for addresses that have no account: both are treated the same way.
/// </summary>
public sealed class SignInThrottle
{
    public long Id { get; set; }

    public string AccountKey { get; set; } = string.Empty;

    /// <summary>"address:...", "device:..." or "*" for all sources that are not a known device of the account.</summary>
    public string Source { get; set; } = string.Empty;

    public int Failures { get; set; }

    public DateTime WindowStartUtc { get; set; }

    public DateTime? BlockedUntilUtc { get; set; }
}

/// <summary>A one-time recovery code, stored as a hash. The row is deleted when it is used.</summary>
public sealed class RecoveryCode
{
    public long Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    public string CodeHash { get; set; } = string.Empty;
}

/// <summary>How far a sign-in has got. Only <see cref="Full"/> may use the application.</summary>
public enum SessionStage
{
    /// <summary>Not used any more. It and <see cref="SecondFactorSetupRequired"/> stay so that a session row of an earlier build can still be read; such a session is refused.</summary>
    CodeRequired,
    PasswordChangeRequired,
    SecondFactorSetupRequired,
    Full,
}

/// <summary>A session as the server knows it. The browser only holds a random token inside an encrypted cookie; here is its SHA-256.</summary>
public sealed class UserSession
{
    public long Id { get; set; }

    public string TokenHash { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    public SessionStage Stage { get; set; }

    /// <summary>Not used since the second factor was removed from sign-in. The column stays.</summary>
    public bool SecondFactorUsed { get; set; }

    public string SecurityStamp { get; set; } = string.Empty;

    public DateTime CreatedAtUtc { get; set; }

    public DateTime LastSeenAtUtc { get; set; }

    public DateTime ExpiresAtUtc { get; set; }

    public DateTime? RevokedAtUtc { get; set; }
}

/// <summary>
/// Where a role applies: one department and one cost centre, or all cost centres of one department ("*"). For an Approver also up to which amount.
/// Without a grant, a role gives access to no procurement record.
/// </summary>
public sealed class AccessGrant
{
    public const string Any = "*";

    public long Id { get; set; }

    public string UserId { get; set; } = string.Empty;

    /// <summary>The role it was given for. It means nothing after the role has changed.</summary>
    public string Role { get; set; } = string.Empty;

    public string Department { get; set; } = string.Empty;

    public string CostCentreCode { get; set; } = string.Empty;

    /// <summary>Approver only: the largest transaction, in NZD cents.</summary>
    public long? MaxTransactionCents { get; set; }
}

/// <summary>One identity event. Rows are only ever added. Never holds a password, code, secret, token or a user name that somebody typed.</summary>
public sealed class SecurityEvent
{
    public long Id { get; set; }

    public DateTime AtUtc { get; set; }

    public string Type { get; set; } = string.Empty;

    /// <summary>The account it is about, if there is one.</summary>
    public string? UserId { get; set; }

    /// <summary>Who did it: a user id, or "operator:NAME" for the command-line tool.</summary>
    public string? ActorId { get; set; }

    /// <summary>A short code or a value such as a role name.</summary>
    public string? Detail { get; set; }

    public string? RemoteAddress { get; set; }
}

public static class SecurityEventTypes
{
    public const string SignedIn = "SignedIn";
    public const string SignInFailed = "SignInFailed";
    public const string SignedOut = "SignedOut";
    public const string AccountCreated = "AccountCreated";
    public const string AccountDisabled = "AccountDisabled";
    public const string AccountEnabled = "AccountEnabled";
    public const string AccountLockedOut = "AccountLockedOut";
    public const string SignInPaused = "SignInPaused";
    public const string AccountUnlocked = "AccountUnlocked";
    public const string RoleAssigned = "RoleAssigned";
    public const string RoleRemoved = "RoleRemoved";
    public const string ScopeGranted = "ScopeGranted";
    public const string ScopeRemoved = "ScopeRemoved";
    public const string PasswordReset = "PasswordReset";
    public const string PasswordChanged = "PasswordChanged";
    public const string SecondFactorReset = "SecondFactorReset";
    public const string SessionsRevoked = "SessionsRevoked";
    public const string AccessDenied = "AccessDenied";
    public const string ProcurementRunRequested = "ProcurementRunRequested";
    public const string AgentRunCompleted = "AgentRunCompleted";

    /// <summary>A protected order action was refused because a check on identity, content or signature failed.</summary>
    public const string OrderSecurityFailure = "OrderSecurityFailure";

    /// <summary>The order evidence ledger could not be trusted or written. Protected actions stop.</summary>
    public const string EvidenceLedgerFailure = "EvidenceLedgerFailure";
}
