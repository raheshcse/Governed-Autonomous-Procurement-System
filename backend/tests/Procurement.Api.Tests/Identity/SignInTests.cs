using System.Net;
using System.Text.RegularExpressions;
using Microsoft.EntityFrameworkCore;
using Procurement.Identity;

namespace Procurement.Api.Tests.Identity;

/// <summary>Phase 10: login, logout, sessions, cookies, CSRF and passwords, through the real HTTP pipeline. Email and password are the whole sign-in.</summary>
public sealed class SignInTests : IDisposable
{
    private readonly IdentityWorld _w = new();

    public void Dispose() => _w.Dispose();

    // ---------- login ----------

    [Fact]
    public async Task A_correct_password_signs_in_and_says_who_it_is()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var b = _w.Open();
        Assert.Equal(HttpStatusCode.Unauthorized, await b.StatusAsync("/api/products"));

        var (status, json) = await b.TryAsync(email.ToUpperInvariant(), _w.Passwords[email]);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(("Full", email, "Requester"), (json.GetProperty("stage").GetString(), json.GetProperty("user").GetProperty("email").GetString(), json.GetProperty("user").GetProperty("role").GetString()));
        Assert.Equal(HttpStatusCode.OK, await b.StatusAsync("/api/products"));
        Assert.Equal("SignedIn:PASSWORD", (await _w.EventsAsync(email))[^1]);
        Assert.NotNull((await _w.UserAsync(email)).LastSignInAtUtc);
    }

    [Fact]
    public async Task Every_refused_login_gets_the_same_answer_whatever_the_reason()
    {
        var active = await _w.AddAsync(HumanRoles.Requester, "active@example.test");
        var disabled = await _w.AddAsync(HumanRoles.Requester, "disabled@example.test");
        var locked = await _w.AddAsync(HumanRoles.Requester, "locked@example.test");
        var noRole = await _w.AddAsync(HumanRoles.Requester, "norole@example.test");
        await _w.OperateAsync(disabled, (a, u) => a.SetDisabledAsync(u, true));
        await _w.OperateAsync(noRole, (a, u) => a.SetRoleAsync(u, null));
        await _w.WithAsync(async s => await ((AccountService)s.GetService(typeof(AccountService))!).CreateAsync("nopassword@example.test", HumanRoles.Auditor));
        using var b = _w.Open();
        await _w.DbAsync(db => db.Users.Where(u => u.Email == locked).ExecuteUpdateAsync(s => s.SetProperty(u => u.LockoutEnd, DateTimeOffset.UtcNow.AddMinutes(10))));

        var answers = new List<string>();
        foreach (var (email, password) in new[]
        {
            (active, "wrong"), ("nobody@example.test", "wrong"), (disabled, _w.Passwords[disabled]), (locked, _w.Passwords[locked]), (noRole, _w.Passwords[noRole]), ("nopassword@example.test", ""), ("nopassword@example.test", "x"),
            ("", ""), (active, new string('a', 129)), (new string('a', 300) + "@example.test", "x"),
        })
        {
            var (status, json) = await b.TryAsync(email, password);
            Assert.Equal(HttpStatusCode.Unauthorized, status);
            Assert.Equal("SIGN_IN_FAILED", json.GetProperty("code").GetString());
            Assert.Equal("SignedOut", await b.StageAsync());
            answers.Add(Regex.Replace(json.ToString(), "\"traceId\":\"[^\"]*\"", ""));
        }

        Assert.Single(answers.Distinct());
        Assert.Contains("SignInFailed:ACCOUNT_DISABLED", await _w.EventsAsync(disabled)); // the reason is only in the events
        Assert.Contains("SignInFailed:ACCOUNT_LOCKED", await _w.EventsAsync(locked));
        Assert.Contains("SignInFailed:NO_PASSWORD_SET", await _w.EventsAsync("nopassword@example.test"));
    }

    [Fact]
    public async Task An_unknown_account_costs_the_same_password_check_as_a_known_one()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var b = _w.Open();
        await b.TryAsync(email, "warm up");
        await b.TryAsync("nobody@example.test", "warm up");
        async Task<double> MedianAsync(string who)
        {
            var times = new List<double>();
            for (var i = 0; i < 4; i++)
            {
                var watch = System.Diagnostics.Stopwatch.StartNew();
                await b.PostAsync("/api/auth/login", new { email = who, password = "wrong" });
                times.Add(watch.Elapsed.TotalMilliseconds);
            }

            return times.Order().ElementAt(1);
        }

        var (known, unknown) = (await MedianAsync(email), await MedianAsync("nobody@example.test"));

        Assert.True(unknown > known * 0.3, $"unknown {unknown:F0} ms, known {known:F0} ms"); // without the dummy check it would be a few milliseconds
    }

    [Fact]
    public async Task Five_wrong_passwords_stop_that_source_for_a_while_and_an_operator_can_lift_it()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var b = _w.Open();
        for (var i = 0; i < 5; i++)
        {
            await b.TryAsync(email, "wrong");
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await b.TryAsync(email, _w.Passwords[email])).Status);
        Assert.Contains("SignInFailed:TOO_MANY_FROM_THIS_SOURCE", await _w.EventsAsync(email));
        Assert.Null((await _w.UserAsync(email)).LockoutEnd); // the account itself is not locked
        await _w.OperateAsync(email, (a, u) => a.UnlockAsync(u));
        Assert.Equal("Full", await b.SignInAsync(email));

        using var other = _w.Open();
        other.Address = "203.0.113.9";
        for (var i = 0; i < 5; i++)
        {
            await other.TryAsync(email, "wrong");
        }

        Assert.Equal(HttpStatusCode.OK, await b.StatusAsync("/api/products")); // a stranger cannot throw a signed-in person out
        _w.Clock.Ahead = TimeSpan.FromMinutes(16);
        Assert.Equal("Full", await other.SignInAsync(email));
    }

    [Fact]
    public async Task Guessing_in_parallel_does_not_get_around_the_limit()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        var browsers = Enumerable.Range(0, 12).Select(_ => _w.Open()).ToList();
        foreach (var b in browsers)
        {
            await b.StageAsync();
        }

        await Task.WhenAll(browsers.Select(b => b.PostAsync("/api/auth/login", new { email, password = "wrong" })));

        var events = await _w.EventsAsync(email);
        Assert.Equal(5, events.Count(e => e == "SignInFailed:WRONG_PASSWORD")); // the other seven were refused without a guess
        Assert.Equal(7, events.Count(e => e == "SignInFailed:TOO_MANY_FROM_THIS_SOURCE"));
        browsers.ForEach(b => b.Dispose());
    }

    [Fact]
    public async Task Too_many_attempts_from_one_address_are_stopped_for_all_accounts()
    {
        using var w = new IdentityWorld();
        w.Settings["Identity:SignInAttemptsPerMinute"] = "6";
        using var b = w.Open();
        await b.StageAsync();
        var seen = new List<HttpStatusCode>();
        for (var i = 0; i < 8; i++)
        {
            seen.Add((await b.PostAsync("/api/auth/login", new { email = $"n{i}@example.test", password = "x" })).Status);
        }

        Assert.Equal(6, seen.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(2, seen.Count(s => s == HttpStatusCode.TooManyRequests));
        Assert.Equal(HttpStatusCode.OK, await b.StatusAsync("/api/auth/session"));
    }

    // ---------- logout and sessions ----------

    [Fact]
    public async Task Logout_ends_the_session_on_the_server_so_a_copy_of_the_cookie_is_worthless()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester);
        await b.SignInAsync("requester@example.test");
        var stolen = b.SetCookies.Single(c => c.StartsWith("__Host-procurement-session=", StringComparison.Ordinal)).Split(';')[0];
        Assert.Equal(HttpStatusCode.OK, await WithCookieAsync(stolen));

        var (status, json) = await b.PostAsync("/api/auth/logout");

        Assert.Equal((HttpStatusCode.OK, "SignedOut"), (status, json.GetProperty("stage").GetString()));
        Assert.Contains(b.SetCookies, c => c.StartsWith("__Host-procurement-session=;", StringComparison.Ordinal) && c.Contains("1970"));
        Assert.Equal(HttpStatusCode.Unauthorized, await b.StatusAsync("/api/products"));
        Assert.Equal(HttpStatusCode.Unauthorized, await WithCookieAsync(stolen));
        Assert.Contains("SignedOut", await _w.EventsAsync("requester@example.test"));
        Assert.Equal("Full", await b.SignInAsync("requester@example.test")); // the new CSRF token works for the next login
    }

    private async Task<HttpStatusCode> WithCookieAsync(string cookie)
    {
        using var http = _w.CreateDefaultClient();
        http.DefaultRequestHeaders.Add("Cookie", cookie);
        return (await http.GetAsync("/api/products")).StatusCode;
    }

    [Fact]
    public async Task A_session_ends_when_it_is_not_used_and_after_eight_hours_in_any_case()
    {
        using var idle = await _w.SignedInAsync(HumanRoles.Requester);
        _w.Clock.Ahead = TimeSpan.FromMinutes(29);
        Assert.Equal(HttpStatusCode.OK, await idle.StatusAsync("/api/products"));
        _w.Clock.Ahead = TimeSpan.FromMinutes(58);
        Assert.Equal(HttpStatusCode.OK, await idle.StatusAsync("/api/products")); // each use counts
        _w.Clock.Ahead = TimeSpan.FromMinutes(89);
        Assert.Equal(HttpStatusCode.Unauthorized, await idle.StatusAsync("/api/products"));

        using var busy = _w.Open();
        await busy.SignInAsync("requester@example.test");
        for (var minutes = 25; minutes < 480; minutes += 25)
        {
            _w.Clock.Ahead = TimeSpan.FromMinutes(89 + minutes);
            Assert.Equal(HttpStatusCode.OK, await busy.StatusAsync("/api/products"));
        }

        _w.Clock.Ahead = TimeSpan.FromMinutes(89 + 481);
        Assert.Equal(HttpStatusCode.Unauthorized, await busy.StatusAsync("/api/products"));
    }

    public static TheoryData<string> Changes => ["revoke", "disable", "role", "password", "factor"];

    [Theory]
    [MemberData(nameof(Changes))]
    public async Task Whatever_changes_the_rights_of_a_person_ends_all_sessions_at_once(string change)
    {
        using var one = await _w.SignedInAsync(HumanRoles.Requester);
        using var two = _w.Open();
        await two.SignInAsync("requester@example.test");

        await _w.OperateAsync("requester@example.test", (a, u) => change switch
        {
            "revoke" => a.RevokeSessionsAsync(u),
            "disable" => a.SetDisabledAsync(u, true),
            "role" => a.SetRoleAsync(u, HumanRoles.Auditor),
            "password" => a.SetPasswordAsync(u, TestSignIn.NewPassword(), false),
            _ => a.ResetSecondFactorAsync(u),
        });

        Assert.Equal(HttpStatusCode.Unauthorized, await one.StatusAsync("/api/products"));
        Assert.Equal(HttpStatusCode.Unauthorized, await two.StatusAsync("/api/products"));
    }

    [Fact]
    public async Task A_session_id_from_before_the_login_is_never_the_one_after_it()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var b = _w.Open();
        await b.SignInAsync(email);
        var first = Session(b);
        await b.SignInAsync(email);

        Assert.NotEqual(first, Session(b));
        Assert.Equal(HttpStatusCode.Unauthorized, await WithCookieAsync(first)); // the old one ended with the new login
        Assert.Equal(HttpStatusCode.Unauthorized, await WithCookieAsync("__Host-procurement-session=planted-by-somebody"));
    }

    private static string Session(Browser b) => b.SetCookies.Single(c => c.StartsWith("__Host-procurement-session=", StringComparison.Ordinal)).Split(';')[0];

    [Fact]
    public async Task The_cookies_are_locked_down_and_the_database_holds_no_usable_session_token()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var http = _w.CreateDefaultClient(); // plain http, as behind a proxy or on localhost
        var first = await http.GetAsync("/api/auth/session");
        using var b = _w.Open();
        await b.SignInAsync(email);

        foreach (var cookie in first.Headers.GetValues("Set-Cookie").Concat(b.SetCookies))
        {
            Assert.StartsWith("__Host-", cookie);
            foreach (var part in new[] { "secure", "httponly", "samesite=strict", "path=/" })
            {
                Assert.Contains(cookie.Split("; "), p => p.Equals(part, StringComparison.OrdinalIgnoreCase));
            }

            Assert.DoesNotContain("domain=", cookie, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("expires=", cookie, StringComparison.OrdinalIgnoreCase); // gone when the browser is closed
        }

        Assert.Equal("no-store", first.Headers.CacheControl?.ToString().Split(',').Select(v => v.Trim()).FirstOrDefault(v => v == "no-store"));
        var stored = await _w.DbAsync(db => db.Sessions.Select(s => s.TokenHash).ToListAsync());
        Assert.All(stored, h => Assert.Matches("^[0-9a-f]{64}$", h));
        Assert.All(stored, h => Assert.DoesNotContain(h, string.Join('\n', b.SetCookies.Concat(b.Received))));
    }

    // ---------- CSRF ----------

    [Fact]
    public async Task Every_changing_request_needs_the_token_of_this_session()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        using var b = _w.Open();
        await b.StageAsync();
        var anonymous = b.Csrf;
        b.Csrf = string.Empty;
        await RefusedAsync("/api/auth/login"); // also the login itself: nobody can be signed in to somebody else's account from another site

        b.Csrf = anonymous;
        await b.SignInAsync(email);
        var good = b.Csrf;
        foreach (var bad in new[] { string.Empty, "x", anonymous })
        {
            b.Csrf = bad;
            await RefusedAsync("/api/procurement/runs");
            await RefusedAsync("/api/auth/logout");
        }

        using var stranger = await _w.SignedInAsync(HumanRoles.Requester, "other@example.test");
        b.Csrf = stranger.Csrf;
        await RefusedAsync("/api/procurement/runs");
        Assert.Equal("Full", await b.StageAsync());
        b.Csrf = good;
        Assert.Equal(HttpStatusCode.OK, (await b.PostAsync("/api/auth/logout")).Status);

        async Task RefusedAsync(string path)
        {
            var (status, json) = await b.PostAsync(path, new { email, password = _w.Passwords[email], message = "I need a stapler", industryCode = "general" });
            Assert.Equal((HttpStatusCode.BadRequest, "CSRF_TOKEN_INVALID"), (status, json.GetProperty("code").GetString()));
        }
    }

    [Fact]
    public async Task A_token_in_the_form_body_does_not_count()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Requester);
        var response = await b.Http.PostAsync("/api/auth/logout", new FormUrlEncodedContent(new Dictionary<string, string> { ["__RequestVerificationToken"] = b.Csrf, ["X-CSRF-Token"] = b.Csrf }));
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("Full", await b.StageAsync());
    }

    // ---------- passwords ----------

    [Theory]
    [InlineData("Short1!aaaa")]
    [InlineData("alllowercase1!")]
    [InlineData("ALLUPPERCASE1!")]
    [InlineData("NoDigitsInHere!")]
    [InlineData("NoSymbolsInHere1")]
    [InlineData("Aa1!Aa1!Aa1!")]
    [InlineData("My-Requester-2026")]
    [InlineData("")]
    public async Task Weak_passwords_are_refused_and_never_repeated(string weak)
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        var before = (await _w.UserAsync(email)).PasswordHash;

        var refusal = await Assert.ThrowsAsync<AccountRefusedException>(() => _w.OperateAsync(email, (a, u) => a.SetPasswordAsync(u, weak, false)));
        await Assert.ThrowsAsync<AccountRefusedException>(() => _w.OperateAsync(email, (a, u) => a.SetPasswordAsync(u, new string('a', 125) + "A1!x", false)));

        Assert.Equal("PASSWORD_NOT_ACCEPTED", refusal.Code);
        Assert.True(weak.Length == 0 || !refusal.Message.Contains(weak));
        Assert.Equal(before, (await _w.UserAsync(email)).PasswordHash);
    }

    [Fact]
    public async Task Passwords_are_kept_as_a_slow_salted_Identity_hash()
    {
        var one = await _w.AddAsync(HumanRoles.Requester, "one@example.test");
        var two = await _w.AddAsync(HumanRoles.Requester, "two@example.test");
        await _w.OperateAsync(two, (a, u) => a.SetPasswordAsync(u, _w.Passwords[one], false));

        var (first, second) = (Convert.FromBase64String((await _w.UserAsync(one)).PasswordHash!), Convert.FromBase64String((await _w.UserAsync(two)).PasswordHash!));

        Assert.False(first.SequenceEqual(second)); // same password, different salt
        Assert.Equal(1, first[0]); // Identity format 3
        Assert.Equal(2, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(first.AsSpan(1))); // HMAC-SHA512
        Assert.Equal(210_000, System.Buffers.Binary.BinaryPrimitives.ReadInt32BigEndian(first.AsSpan(5)));
    }

    [Fact]
    public async Task A_password_that_must_be_changed_opens_nothing_until_it_is_changed()
    {
        var email = await _w.AddAsync(HumanRoles.Requester);
        await _w.OperateAsync(email, (a, u) => a.SetPasswordAsync(u, _w.Passwords[email], true));
        using var b = _w.Open();
        Assert.Equal("PasswordChangeRequired", await b.SignInAsync(email));
        Assert.Equal(HttpStatusCode.Forbidden, await b.StatusAsync("/api/products"));
        Assert.False((await b.GetAsync("/api/auth/session")).Json.GetProperty("user").ValueKind == System.Text.Json.JsonValueKind.Object);

        var next = TestSignIn.NewPassword();
        Assert.Equal(HttpStatusCode.Unauthorized, (await b.PostAsync("/api/auth/password", new { currentPassword = "wrong", newPassword = next })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.PostAsync("/api/auth/password", new { currentPassword = _w.Passwords[email], newPassword = _w.Passwords[email] })).Status);
        Assert.Equal(HttpStatusCode.BadRequest, (await b.PostAsync("/api/auth/password", new { currentPassword = _w.Passwords[email], newPassword = "weak" })).Status);
        var (status, json) = await b.PostAsync("/api/auth/password", new { currentPassword = _w.Passwords[email], newPassword = next });

        Assert.Equal((HttpStatusCode.OK, "Full"), (status, json.GetProperty("stage").GetString()));
        Assert.Equal(HttpStatusCode.OK, await b.StatusAsync("/api/products"));
        Assert.Contains("PasswordChanged", await _w.EventsAsync(email));
        using var old = _w.Open();
        Assert.Equal(HttpStatusCode.Unauthorized, (await old.TryAsync(email, _w.Passwords[email])).Status);
    }

    [Fact]
    public async Task Changing_the_own_password_signs_all_other_devices_out()
    {
        using var here = await _w.SignedInAsync(HumanRoles.Requester);
        using var elsewhere = _w.Open();
        await elsewhere.SignInAsync("requester@example.test");

        await here.PostAsync("/api/auth/password", new { currentPassword = _w.Passwords["requester@example.test"], newPassword = TestSignIn.NewPassword() });

        Assert.Equal(HttpStatusCode.OK, await here.StatusAsync("/api/products"));
        Assert.Equal(HttpStatusCode.Unauthorized, await elsewhere.StatusAsync("/api/products"));
    }

    // ---------- email and password are the whole sign-in ----------

    [Theory]
    [InlineData(HumanRoles.Administrator, "/api/admin/accounts")]
    [InlineData(HumanRoles.Requester, "/api/products")]
    [InlineData(HumanRoles.Approver, "/api/products")]
    [InlineData(HumanRoles.Auditor, "/api/audit/security-events")]
    public async Task Every_role_signs_in_with_email_and_password_only(string role, string path)
    {
        var email = await _w.AddAsync(role);
        using var b = _w.Open();

        var (status, json) = await b.TryAsync(email, _w.Passwords[email]);

        Assert.Equal((HttpStatusCode.OK, "Full"), (status, json.GetProperty("stage").GetString()));
        Assert.Equal(["email", "id", "role", "scopes"], json.GetProperty("user").EnumerateObject().Select(p => p.Name).Order().ToArray());
        Assert.Equal(HttpStatusCode.OK, await b.StatusAsync(path));
        Assert.Contains("SignedIn:PASSWORD", await _w.EventsAsync(email));
    }

    [Theory]
    [InlineData(HumanRoles.Administrator)]
    [InlineData(HumanRoles.Requester)]
    public async Task An_account_that_turned_a_second_factor_on_earlier_is_not_asked_for_it(string role)
    {
        var email = await _w.AddAsync(role);
        await _w.DbAsync(db => db.Users.ExecuteUpdateAsync(s => s.SetProperty(u => u.TwoFactorEnabled, true)));
        using var b = _w.Open();

        Assert.Equal("Full", await b.SignInAsync(email));
        Assert.True((await _w.UserAsync(email)).TwoFactorEnabled); // nothing stored is changed by signing in
    }

    [Theory]
    [InlineData("CodeRequired")]
    [InlineData("SecondFactorSetupRequired")]
    public async Task A_half_finished_sign_in_of_the_earlier_build_counts_for_nothing_and_the_person_signs_in_again(string stage)
    {
        using var b = await _w.SignedInAsync(HumanRoles.Administrator);
        await _w.DbAsync(db => db.Database.ExecuteSqlAsync($"UPDATE Sessions SET Stage = {stage}"));

        Assert.Equal(HttpStatusCode.Unauthorized, await b.StatusAsync("/api/admin/accounts"));
        Assert.Equal("SignedOut", await b.StageAsync());
        Assert.Equal("Full", await b.SignInAsync("administrator@example.test"));
        Assert.Equal(HttpStatusCode.OK, await b.StatusAsync("/api/admin/accounts"));
    }

    [Theory]
    [InlineData("/api/auth/code")]
    [InlineData("/api/auth/recovery-code")]
    [InlineData("/api/auth/second-factor/begin")]
    [InlineData("/api/auth/second-factor/confirm")]
    [InlineData("/api/auth/second-factor/recovery-codes")]
    [InlineData("/api/admin/accounts/anybody/reset-second-factor")]
    public async Task The_second_factor_addresses_are_gone(string path)
    {
        using var b = await _w.SignedInAsync(HumanRoles.Administrator);

        Assert.Equal(HttpStatusCode.NotFound, (await b.PostAsync(path, new { code = "123456", password = "x" })).Status);
    }

    [Fact]
    public async Task An_unfinished_login_runs_out()
    {
        var email = await _w.AddAsync(HumanRoles.Approver);
        await _w.OperateAsync(email, (a, u) => a.SetPasswordAsync(u, _w.Passwords[email], true)); // must choose a new one first
        using var b = _w.Open();
        Assert.Equal("PasswordChangeRequired", await b.SignInAsync(email));
        _w.Clock.Ahead = TimeSpan.FromMinutes(11);

        Assert.Equal(HttpStatusCode.Unauthorized, (await b.PostAsync("/api/auth/password", new { currentPassword = _w.Passwords[email], newPassword = TestSignIn.NewPassword() })).Status);
        Assert.Equal("SignedOut", await b.StageAsync());
    }

    // ---------- nothing secret anywhere ----------

    [Fact]
    public async Task No_password_or_token_reaches_the_logs_the_events_the_database_or_another_answer()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Administrator);
        const string email = "administrator@example.test";
        const string typed = "I-typed-my-Passw0rd-here@example.test";
        var next = TestSignIn.NewPassword();
        await b.PostAsync("/api/auth/password", new { currentPassword = _w.Passwords[email], newPassword = next });
        var cookie = Session(b).Split('=', 2)[1];
        using var stranger = _w.Open();
        await stranger.TryAsync(typed, next + "x");
        await b.GetAsync("/api/admin/accounts");
        await b.PostAsync("/api/auth/logout");

        string logs;
        lock (_w.Logs)
        {
            logs = string.Join('\n', _w.Logs);
        }

        var events = string.Join('\n', await _w.DbAsync(db => db.SecurityEvents.Select(e => e.Type + e.UserId + e.ActorId + e.Detail + e.RemoteAddress).ToListAsync()));
        _w.Dispose();
        var secrets = new[] { _w.Passwords[email], next, cookie, typed };
        Assert.All(secrets, s => Assert.DoesNotContain(s, logs));
        Assert.All(secrets, s => Assert.DoesNotContain(s, events));
        Assert.All(secrets.Take(2).Append(cookie), s => Assert.DoesNotContain(s, string.Join('\n', b.Received.Concat(stranger.Received))));
        Assert.Contains("9101 Security event SignedOut", logs);
        Assert.DoesNotContain(b.Received, r => r.Contains("passwordHash", StringComparison.OrdinalIgnoreCase) || r.Contains("securityStamp", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task The_database_file_holds_no_secret_in_clear_text()
    {
        using var b = await _w.SignedInAsync(HumanRoles.Administrator);
        var bytes = File.ReadAllBytes(_w.IdentityPath).Concat(File.Exists(_w.IdentityPath + "-wal") ? File.ReadAllBytes(_w.IdentityPath + "-wal") : []).ToArray();
        var text = System.Text.Encoding.Latin1.GetString(bytes);
        Assert.Contains("administrator@example.test", text); // it is the right file
        Assert.DoesNotContain(_w.Passwords["administrator@example.test"], text);
    }
}
