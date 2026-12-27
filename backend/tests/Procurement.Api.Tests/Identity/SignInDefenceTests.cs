using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Options;
using Procurement.Identity;

namespace Procurement.Api.Tests.Identity;

/// <summary>
/// The final review of Phase 10: a stranger cannot lock somebody out, the time of an answer does not show whether an account exists, the key folder is protected,
/// accounts of the earlier tables still work, and the assistant has a limit.
/// </summary>
public sealed class SignInDefenceTests : IDisposable
{
    private readonly IdentityWorld _w = new();

    public void Dispose() => _w.Dispose();

    private static string WithoutTraceId(JsonElement json) => Regex.Replace(json.ToString(), "\"traceId\":\"[^\"]*\"", "");

    private async Task<Browser> StrangerAsync(int number)
    {
        var stranger = _w.Open();
        stranger.Address = $"203.0.113.{number}";
        await stranger.StageAsync();
        return stranger;
    }

    // ---------- a stranger cannot lock the owner out ----------

    [Fact]
    public async Task Guesses_from_everywhere_do_not_lock_the_account_and_the_owners_own_browser_still_gets_in()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var owner = _w.Open();
        owner.Address = "198.51.100.1";
        Assert.Equal("Full", await owner.SignInAsync(email));
        await owner.PostAsync("/api/auth/logout");

        var guesses = 0;
        for (var address = 1; address <= 8; address++)
        {
            using var stranger = await StrangerAsync(address);
            for (var i = 0; i < 6; i++, guesses++)
            {
                await stranger.PostAsync("/api/auth/login", new { email, password = "wrong " + guesses });
            }
        }

        var account = await _w.UserAsync(email);
        Assert.Equal((null, 0), (account.LockoutEnd, account.AccessFailedCount));
        var events = await _w.EventsAsync(email);
        Assert.Equal(SignInGuard.AllUnknownSources, events.Count(e => e == "SignInFailed:WRONG_PASSWORD")); // after that nobody unknown gets a guess
        Assert.Single(events, e => e == "SignInPaused:NEW_DEVICES");
        Assert.DoesNotContain("AccountLockedOut", events);
        owner.Address = "203.0.113.1"; // even from an address that the stranger has used up
        Assert.Equal("Full", await owner.SignInAsync(email));

        using var newDevice = _w.Open();
        newDevice.Address = "198.51.100.77";
        Assert.Equal(HttpStatusCode.Unauthorized, (await newDevice.TryAsync(email, _w.Passwords[email])).Status); // the price of the protection
        Assert.True(await _w.WithAsync(async s => await ((SignInGuard)s.GetService(typeof(SignInGuard))!).NewDevicesPausedAsync(SignInGuard.AccountKey(email.ToUpperInvariant()))));
        _w.Clock.Ahead = TimeSpan.FromMinutes(16);
        Assert.Equal("Full", await newDevice.SignInAsync(email));
    }

    [Fact]
    public async Task The_owners_browser_has_only_five_wrong_tries_too()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var owner = _w.Open();
        await owner.SignInAsync(email);
        await owner.PostAsync("/api/auth/logout");

        for (var i = 0; i < 5; i++)
        {
            await owner.TryAsync(email, "wrong");
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await owner.TryAsync(email, _w.Passwords[email])).Status);
    }

    [Fact]
    public async Task A_device_cookie_of_another_account_or_an_altered_one_counts_for_nothing()
    {
        var victim = await _w.AddAsync(HumanRoles.Requester, "victim@example.test");
        var own = await _w.AddAsync(HumanRoles.Requester, "own@example.test");
        using var attacker = _w.Open();
        attacker.Address = "203.0.113.200";
        await attacker.SignInAsync(own); // a real device cookie, but for the attacker's own account
        await attacker.PostAsync("/api/auth/logout");
        using var altered = _w.Open();
        altered.Address = "203.0.113.201";
        altered.Http.DefaultRequestHeaders.Add("Cookie", "__Host-procurement-device=CfDJ8forged");
        for (var address = 1; address <= 5; address++)
        {
            using var stranger = await StrangerAsync(address);
            for (var i = 0; i < 5; i++)
            {
                await stranger.PostAsync("/api/auth/login", new { email = victim, password = "wrong" });
            }
        }

        foreach (var browser in new[] { attacker, altered })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await browser.TryAsync(victim, _w.Passwords[victim])).Status);
        }

        Assert.Equal(2, (await _w.EventsAsync(victim)).Count(e => e == "SignInFailed:NEW_DEVICES_PAUSED"));
    }

    [Fact]
    public async Task After_a_password_reset_no_browser_counts_as_known()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var old = _w.Open();
        old.Address = "203.0.113.50";
        await old.SignInAsync(email); // for example a thief who had the old password
        await old.PostAsync("/api/auth/logout");
        _w.Passwords[email] = TestSignIn.NewPassword();
        await _w.OperateAsync(email, (a, u) => a.SetPasswordAsync(u, _w.Passwords[email], false));
        for (var address = 1; address <= 5; address++)
        {
            using var stranger = await StrangerAsync(address);
            for (var i = 0; i < 5; i++)
            {
                await stranger.PostAsync("/api/auth/login", new { email, password = "wrong" });
            }
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await old.TryAsync(email, _w.Passwords[email])).Status);
        Assert.Contains("SignInFailed:NEW_DEVICES_PAUSED", await _w.EventsAsync(email));
    }

    [Fact]
    public async Task The_device_cookie_is_locked_down_and_opens_nothing()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var b = _w.Open();
        await b.SignInAsync(email);
        var cookie = Assert.Single(b.SetCookies, c => c.StartsWith("__Host-procurement-device=", StringComparison.Ordinal)).ToLowerInvariant();
        foreach (var part in new[] { "secure", "httponly", "samesite=strict", "path=/", "max-age=" })
        {
            Assert.Contains(part, cookie);
        }

        Assert.DoesNotContain("domain=", cookie);
        Assert.DoesNotContain((await _w.UserAsync(email)).Id, cookie); // encrypted

        using var thief = _w.Open();
        thief.Http.DefaultRequestHeaders.Add("Cookie", b.SetCookies.Single(c => c.StartsWith("__Host-procurement-device=", StringComparison.Ordinal)).Split(';')[0]);
        Assert.Equal(HttpStatusCode.Unauthorized, await thief.StatusAsync("/api/products"));
        Assert.Equal("SignedOut", await thief.StageAsync());
    }

    [Fact]
    public async Task An_address_without_an_account_is_limited_exactly_like_one_with()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        var answers = new List<string>();
        foreach (var who in new[] { email, "nobody@example.test" })
        {
            for (var address = 1; address <= 6; address++)
            {
                using var stranger = await StrangerAsync(address + (who == email ? 0 : 100));
                for (var i = 0; i < 6; i++)
                {
                    var (status, json) = await stranger.PostAsync("/api/auth/login", new { email = who, password = "wrong" });
                    Assert.Equal(HttpStatusCode.Unauthorized, status);
                    answers.Add(WithoutTraceId(json));
                }
            }
        }

        Assert.Single(answers.Distinct());
        var rows = await _w.DbAsync(db => db.SignInThrottles.AsNoTracking().ToListAsync());
        var byAccount = rows.GroupBy(r => r.AccountKey).Select(g => string.Join(",", g.Select(r => $"{(r.Source == "*" ? "*" : "a")}{r.Failures}{(r.BlockedUntilUtc is null ? "" : "!")}").Order())).ToList();
        Assert.Equal(2, byAccount.Count);
        Assert.Equal(byAccount[0], byAccount[1]);
        Assert.DoesNotContain(rows, r => r.AccountKey.Contains('@')); // the typed address is not stored here
    }

    [Theory]
    [InlineData("2001:db8:1:2::1", "2001:db8:1:2:ffff::9", true)] // one customer's /64
    [InlineData("2001:db8:1:2::1", "2001:db8:1:3::1", false)]
    [InlineData("::ffff:203.0.113.5", "203.0.113.5", true)]
    [InlineData("203.0.113.5", "203.0.113.6", false)]
    public void Addresses_that_belong_together_are_counted_together(string one, string two, bool same) =>
        Assert.Equal(same, SignInGuard.SourceKey(new(one), false) == SignInGuard.SourceKey(new(two), false));

    // ---------- the time of a refusal ----------

    [Fact]
    public async Task A_refusal_never_answers_faster_than_the_minimum_whether_the_account_exists_or_not()
    {
        _w.Settings["Identity:Session:RefusedSignInMinimum"] = "00:00:00.700";
        var email = await _w.AddAsync(HumanRoles.Requester);
        var disabled = await _w.AddAsync(HumanRoles.Requester, "disabled@example.test");
        await _w.OperateAsync(disabled, (a, u) => a.SetDisabledAsync(u, true));
        var number = 0;
        foreach (var who in new[] { email, "nobody@example.test", disabled, "" })
        {
            using var b = await StrangerAsync(++number);
            var watch = System.Diagnostics.Stopwatch.StartNew();
            Assert.Equal(HttpStatusCode.Unauthorized, (await b.PostAsync("/api/auth/login", new { email = who, password = "wrong" })).Status);
            Assert.True(watch.Elapsed.TotalMilliseconds >= 690, $"'{who}' was answered after {watch.Elapsed.TotalMilliseconds:F0} ms");
        }
    }

    // ---------- the keys of cookies and tokens ----------

    [Fact]
    public async Task The_keys_are_in_their_own_folder_and_only_the_service_account_can_read_them()
    {
        var keys = Path.Combine(_w.Folder, "keys");
        _w.Settings["Identity:KeyFolder"] = keys;
        using var b = await _w.SignedInAsync(HumanRoles.Approver);

        Assert.NotEmpty(Directory.GetFiles(keys, "*.xml"));
        Assert.False(File.Exists(Path.Combine(_w.Folder, "key.xml"))); // not beside the database
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(keys));
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(_w.IdentityPath));
        }
    }

    [Fact]
    public void A_named_certificate_that_is_not_there_stops_the_start()
    {
        _w.Settings["Identity:KeyCertificateThumbprint"] = "0000000000000000000000000000000000000000";

        var refused = Assert.ThrowsAny<Exception>(() => _w.Open());

        Assert.Contains("Identity:KeyCertificateThumbprint", refused.ToString());
    }

    // ---------- accounts from the earlier tables ----------

    [Fact]
    public async Task An_account_of_the_earlier_tables_signs_in_after_the_upgrade_with_the_same_password_and_keeps_its_stored_data()
    {
        const string email = "old.approver@example.test", id = "11111111-2222-3333-4444-555555555555", secret = "JBSWY3DPEHPK3PXPJBSWY3DPEHPK3PXP";
        var keys = Path.Combine(_w.Folder, "keys");
        _w.Settings["Identity:KeyFolder"] = keys;
        var password = TestSignIn.NewPassword();
        var hash = new PasswordHasher<HumanUser>(Options.Create(new PasswordHasherOptions { IterationCount = 210_000 })).HashPassword(new HumanUser(), password);
        var protectedSecret = DataProtectionProvider.Create(new DirectoryInfo(keys), o => o.SetApplicationName("Procurement.Identity")).CreateProtector("Procurement.Identity.AuthenticatorKey.v1").Protect(secret);
        var codeHash = Convert.ToHexStringLower(Rfc2898DeriveBytes.Pbkdf2("ABCDEFGHJK", Encoding.UTF8.GetBytes(id), 100_000, HashAlgorithmName.SHA256, 32));
        await using (var db = new HumanIdentityDbContext(new DbContextOptionsBuilder<HumanIdentityDbContext>().UseSqlite($"Data Source={_w.IdentityPath};Pooling=False").Options))
        {
            await db.GetService<IMigrator>().MigrateAsync("20261227040000_AddHumanIdentity");
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "Users" VALUES ({id},{email},{email.ToUpperInvariant()},{hash},'Approver',0,0,1,{protectedSecret},NULL,0,NULL,'STAMP','C','2026-12-01 09:00:00',NULL)
                """);
            await db.Database.ExecuteSqlAsync($"""INSERT INTO "RecoveryCodes"("UserId","CodeHash") VALUES ({id},{codeHash})""");
        }

        _w.Passwords[email] = password;
        using var b = _w.Open(); // the application upgrades the file when it starts
        Assert.Equal("Full", await b.SignInAsync(email)); // although the account had a second factor
        Assert.Equal(protectedSecret, (await _w.DbAsync(db => db.UserTokens.AsNoTracking().SingleAsync())).Value);
        Assert.Equal(codeHash, (await _w.DbAsync(db => db.RecoveryCodes.AsNoTracking().SingleAsync())).CodeHash);
    }

    // ---------- the assistant ----------

    [Fact]
    public async Task Each_person_has_a_limit_of_assistant_requests_of_the_own()
    {
        _w.Settings["ProcurementAgent:RequestsPerMinutePerUser"] = "2";
        using var one = await _w.SignedInAsync(HumanRoles.Requester, "one@example.test");
        using var two = await _w.SignedInAsync(HumanRoles.Requester, "two@example.test");
        var run = new { message = "I need a stapler", industryCode = "general" };

        Assert.Equal(HttpStatusCode.OK, (await one.PostAsync("/api/procurement/runs", run)).Status);
        Assert.Equal(HttpStatusCode.OK, (await one.PostAsync("/api/procurement/runs", run)).Status);
        var (status, json) = await one.PostAsync("/api/procurement/runs", run);

        Assert.Equal((HttpStatusCode.TooManyRequests, "TOO_MANY_REQUESTS"), (status, json.GetProperty("code").GetString()));
        Assert.Equal(HttpStatusCode.OK, (await two.PostAsync("/api/procurement/runs", run)).Status);
        Assert.Equal(HttpStatusCode.OK, await one.StatusAsync("/api/products")); // only the assistant is limited
    }
}
