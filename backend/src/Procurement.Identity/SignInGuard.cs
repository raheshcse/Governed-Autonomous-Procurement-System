using System.Net;
using System.Net.Sockets;
using Microsoft.EntityFrameworkCore;

namespace Procurement.Identity;

/// <summary>Where a sign-in comes from. A device is "known" when it holds a cookie from an earlier complete sign-in to the SAME account with the SAME password.</summary>
public sealed record SignInSource(string? Address = null, string? DeviceUserId = null, string? DeviceId = null, string? DevicePasswordMark = null);

/// <summary>
/// Brute-force protection for the password step that does not let a stranger lock an account.
/// Each source (a known device, otherwise a network address) may get one account's password wrong 5 times in 15 minutes. All unknown sources together may do so 25 times; then new
/// devices wait for 15 minutes, while known devices can still sign in. Wrong second-factor codes are different: whoever gets there knows the password, so Identity locks the account.
/// </summary>
public sealed class SignInGuard(HumanIdentityDbContext db, TimeProvider clock)
{
    public const int PerSource = 5;
    public const int AllUnknownSources = 25;
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(15);
    private const string Everybody = "*";

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    /// <summary>Changes with the password, so that after a password reset no browser counts as known any more.</summary>
    public static string PasswordMark(string? passwordHash) => HumanUserStore.Hash(passwordHash ?? string.Empty)[..16];

    public static string AccountKey(string normalizedEmail) => HumanUserStore.Hash(normalizedEmail);

    public static string SourceKey(SignInSource source, bool knownDevice) => knownDevice ? "device:" + source.DeviceId : "address:" + Network(source.Address);

    /// <summary>One IPv6 customer normally has a whole /64, so it counts as one address.</summary>
    private static string Network(string? address)
    {
        if (!IPAddress.TryParse(address, out var ip))
        {
            return "unknown";
        }

        if (ip.IsIPv4MappedToIPv6)
        {
            return ip.MapToIPv4().ToString();
        }

        return ip.AddressFamily == AddressFamily.InterNetworkV6 && !IPAddress.IsLoopback(ip) ? Convert.ToHexString(ip.GetAddressBytes(), 0, 8) + "/64" : ip.ToString();
    }

    /// <summary>Null when this source may try. Otherwise the reason, for the security events only.</summary>
    public async Task<string?> RefusalAsync(string account, string source, bool knownDevice)
    {
        var now = Now;
        var blocked = await db.SignInThrottles.AsNoTracking().Where(t => t.AccountKey == account && (t.Source == source || t.Source == Everybody) && t.BlockedUntilUtc > now).Select(t => t.Source).ToListAsync();
        return blocked.Contains(source) ? "TOO_MANY_FROM_THIS_SOURCE" : !knownDevice && blocked.Contains(Everybody) ? "NEW_DEVICES_PAUSED" : null;
    }

    /// <summary>Counts one wrong password. True when this one started the pause for new devices.</summary>
    public async Task<bool> FailedAsync(string account, string source, bool knownDevice)
    {
        var old = Now - TimeSpan.FromHours(1);
        var now = Now;
        await db.SignInThrottles.Where(t => t.WindowStartUtc < old && (t.BlockedUntilUtc == null || t.BlockedUntilUtc < now)).ExecuteDeleteAsync();
        await CountAsync(account, source, PerSource);
        var paused = !knownDevice && await CountAsync(account, Everybody, AllUnknownSources);
        await db.SaveChangesAsync();
        return paused;
    }

    private async Task<bool> CountAsync(string account, string source, int limit)
    {
        var now = Now;
        var row = await db.SignInThrottles.SingleOrDefaultAsync(t => t.AccountKey == account && t.Source == source);
        if (row is null)
        {
            db.SignInThrottles.Add(row = new SignInThrottle { AccountKey = account, Source = source, WindowStartUtc = now });
        }
        else if (now - row.WindowStartUtc >= Window || row.BlockedUntilUtc <= now)
        {
            (row.Failures, row.WindowStartUtc, row.BlockedUntilUtc) = (0, now, null);
        }

        if (++row.Failures != limit)
        {
            return false;
        }

        row.BlockedUntilUtc = now + Window;
        return true;
    }

    /// <summary>A correct password: the typing mistakes of this source are forgotten. The count over all sources is not.</summary>
    public async Task SucceededAsync(string account, string source) => await db.SignInThrottles.Where(t => t.AccountKey == account && t.Source == source).ExecuteDeleteAsync();

    /// <summary>An operator or administrator unlocked the account or set a new password. Saved with that change.</summary>
    public async Task ClearAsync(string account) => db.SignInThrottles.RemoveRange(await db.SignInThrottles.Where(t => t.AccountKey == account).ToListAsync());

    public async Task<bool> NewDevicesPausedAsync(string account)
    {
        var now = Now;
        return await db.SignInThrottles.AnyAsync(t => t.AccountKey == account && t.Source == Everybody && t.BlockedUntilUtc > now);
    }
}
