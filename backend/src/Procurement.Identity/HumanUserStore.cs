using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;

namespace Procurement.Identity;

/// <summary>
/// The standard Identity EF Core store (users without role tables). Only two things are different, because the standard store writes them as plain text:
/// the authenticator secret is encrypted with ASP.NET Core Data Protection, and recovery codes are kept as slow salted hashes, one row each.
/// Every save also writes the security events that were added to the same context, so a change and its event are saved together or not at all.
/// </summary>
public sealed class HumanUserStore(HumanIdentityDbContext db, IDataProtectionProvider protection, IdentityErrorDescriber? describer = null)
    : UserOnlyStore<HumanUser, HumanIdentityDbContext>(db, describer)
{
    private readonly HumanIdentityDbContext _db = db;
    private readonly IDataProtector _protector = protection.CreateProtector("Procurement.Identity.AuthenticatorKey.v1");

    /// <summary>Accounts are disabled, not deleted: the events about them must keep their meaning.</summary>
    public override Task<IdentityResult> DeleteAsync(HumanUser user, CancellationToken cancellationToken = default) => throw new NotSupportedException("Accounts are disabled, not deleted.");

    public override Task SetAuthenticatorKeyAsync(HumanUser user, string key, CancellationToken cancellationToken = default) => base.SetAuthenticatorKeyAsync(user, _protector.Protect(key), cancellationToken);

    /// <summary>Null when there is no secret or it cannot be decrypted (other computer or account, lost keys). Then no code is accepted: the account does not fall back to the password alone.</summary>
    public override async Task<string?> GetAuthenticatorKeyAsync(HumanUser user, CancellationToken cancellationToken = default)
    {
        var stored = await base.GetAuthenticatorKeyAsync(user, cancellationToken);
        try
        {
            return stored is null ? null : _protector.Unprotect(stored);
        }
        catch (CryptographicException)
        {
            return null;
        }
    }

    public override async Task ReplaceCodesAsync(HumanUser user, IEnumerable<string> recoveryCodes, CancellationToken cancellationToken = default)
    {
        _db.RecoveryCodes.RemoveRange(await _db.RecoveryCodes.Where(c => c.UserId == user.Id).ToListAsync(cancellationToken));
        _db.RecoveryCodes.AddRange(recoveryCodes.Select(c => new RecoveryCode { UserId = user.Id, CodeHash = RecoveryHash(user.Id, Clean(c)) }));
    }

    public override async Task<bool> RedeemCodeAsync(HumanUser user, string code, CancellationToken cancellationToken = default)
    {
        var hash = RecoveryHash(user.Id, Clean(code));
        var row = await _db.RecoveryCodes.SingleOrDefaultAsync(c => c.UserId == user.Id && c.CodeHash == hash, cancellationToken);
        if (row is not null)
        {
            _db.RecoveryCodes.Remove(row); // saved with the user; a second use at the same moment fails on the missing row
        }

        return row is not null;
    }

    public override Task<int> CountCodesAsync(HumanUser user, CancellationToken cancellationToken = default) => _db.RecoveryCodes.CountAsync(c => c.UserId == user.Id, cancellationToken);

    private static string Clean(string code) => new(code.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant).ToArray());

    /// <summary>A recovery code is short enough to be guessed from a fast hash, so it gets a slow one, salted with the account.</summary>
    private static string RecoveryHash(string userId, string code) => Convert.ToHexStringLower(Rfc2898DeriveBytes.Pbkdf2(code, Encoding.UTF8.GetBytes(userId), 100_000, HashAlgorithmName.SHA256, 32));

    /// <summary>False for text that the e-mail normaliser cannot take (for example U+FFFE).</summary>
    internal static bool IsReadableText(string text)
    {
        try
        {
            _ = text.Normalize();
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    /// <summary>For random values of high entropy and for short-lived codes. Passwords use Identity's slow, salted hash.</summary>
    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
}
