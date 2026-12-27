using Microsoft.AspNetCore.DataProtection;
using Procurement.Identity;

namespace Procurement.Api.Identity;

/// <summary>
/// Remembers on a browser that it has signed in completely to an account. It gives NO access. It only means that strangers' wrong passwords do not stop this browser from trying its own
/// (see <see cref="SignInGuard"/>). Encrypted and signed with Data Protection; it stays after sign-out.
/// </summary>
public sealed class KnownDevices(IDataProtectionProvider protection)
{
    public const string Cookie = "__Host-procurement-device";
    private static readonly TimeSpan Lifetime = TimeSpan.FromDays(90);
    private readonly ITimeLimitedDataProtector _protector = protection.CreateProtector("Procurement.Identity.KnownDevice.v1").ToTimeLimitedDataProtector();

    public SignInSource Source(HttpContext http)
    {
        var address = http.Connection.RemoteIpAddress?.ToString();
        var (user, device, mark) = Read(http);
        return new SignInSource(address, user, device, mark);
    }

    /// <summary>After a complete sign-in. The same browser keeps its number for the same account.</summary>
    public void Remember(HttpContext http, HumanUser account)
    {
        var (user, device, _) = Read(http);
        var id = user == account.Id && device is not null ? device : Guid.NewGuid().ToString("N");
        http.Response.Cookies.Append(Cookie, _protector.Protect($"{account.Id}|{id}|{SignInGuard.PasswordMark(account.PasswordHash)}", Lifetime),
            new CookieOptions { HttpOnly = true, Secure = true, SameSite = SameSiteMode.Strict, Path = "/", MaxAge = Lifetime, IsEssential = true });
    }

    private (string? UserId, string? DeviceId, string? PasswordMark) Read(HttpContext http)
    {
        if (http.Request.Cookies[Cookie] is not { Length: > 0 and < 1024 } value)
        {
            return (null, null, null);
        }

        try
        {
            var parts = _protector.Unprotect(value).Split('|');
            return parts.Length == 3 ? (parts[0], parts[1], parts[2]) : (null, null, null);
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return (null, null, null); // altered, too old, or made with other keys
        }
    }
}
