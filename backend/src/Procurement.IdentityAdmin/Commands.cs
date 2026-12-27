using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Identity;

namespace Procurement.IdentityAdmin;

public static class Commands
{
    public const string Usage = """
    Procurement.IdentityAdmin: accounts of the Governed Autonomous Procurement System.
    Passwords are only ever typed at a prompt. There is no option for a password.

      init-accounts                                      makes the four first accounts, without passwords
      set-password      --email ADDRESS [--require-change yes]      asks for the new password twice
      create-account    --email ADDRESS --role ROLE
      assign-role       --email ADDRESS --role ROLE       replaces the present role and removes its scopes
      remove-role       --email ADDRESS
      grant-scope       --email ADDRESS --department NAME --cost-centre CODE|* [--limit-nzd AMOUNT]      the limit is for an Approver only
      remove-scope      --email ADDRESS --department NAME --cost-centre CODE|*
      disable           --email ADDRESS
      enable            --email ADDRESS
      unlock            --email ADDRESS
      reset-mfa         --email ADDRESS                   removes old authenticator data (sign-in no longer asks for it)
      end-sessions      --email ADDRESS | --all yes
      list
      events            [--take NUMBER]

    Every command also accepts --db FILE. Without it: IDENTITY_DB_PATH, or backend\data\identity.db.
    ROLE is Administrator, Requester, Approver or Auditor.
    Exit codes: 0 done, 1 refused, 2 wrong command, 3 no keyboard for the password, 4 unexpected error.
    """;

    /// <summary>The approved first accounts. They get no password here, so nobody can sign in to them yet.</summary>
    public static readonly IReadOnlyList<(string Email, string Role)> FirstAccounts =
    [
        ("administrator@gmail.com", HumanRoles.Administrator), ("requester@gmail.com", HumanRoles.Requester), ("approver@gmail.com", HumanRoles.Approver), ("auditor@gmail.com", HumanRoles.Auditor),
    ];

    private sealed class UsageException(string message) : Exception(message);

    public static async Task<int> RunAsync(string[] args, ITerminal terminal)
    {
        if (args.Length == 0 || args[0] is "help" or "--help" or "-h")
        {
            terminal.WriteLine(Usage);
            return args.Length == 0 ? 2 : 0;
        }

        try
        {
            return await ExecuteAsync(args[0], Options(args), terminal);
        }
        catch (UsageException ex)
        {
            terminal.WriteError(ex.Message);
            terminal.WriteError("Run it with --help to see the commands.");
            return 2;
        }
        catch (AccountRefusedException ex)
        {
            terminal.WriteError($"Refused ({ex.Code}): {ex.Message}");
            return 1;
        }
        catch (Exception ex)
        {
            terminal.WriteError($"Failed: {ex.GetType().Name}. Nothing is known to have been changed. Check with \"list\"."); // no text: it could hold a path or a value
            return 4;
        }
    }

    private static Dictionary<string, string> Options(string[] args)
    {
        var line = Usage.Split('\n').FirstOrDefault(l => Regex.IsMatch(l, "^ {2}" + Regex.Escape(args[0]) + "( |$|\r)")) ?? throw new UsageException("Unknown command."); // not repeated: it could be a password typed in the wrong place
        var known = Regex.Matches(line, "--[a-z-]+").Select(m => m.Value).Append("--db").ToHashSet(StringComparer.Ordinal);
        var options = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var i = 1; i < args.Length; i += 2)
        {
            if (!known.Contains(args[i]) || i + 1 >= args.Length || !options.TryAdd(args[i], args[i + 1]))
            {
                throw new UsageException(args[i].StartsWith("--pass", StringComparison.OrdinalIgnoreCase)
                    ? "A password is never given on the command line: it would stay in the history. Change it now if it was a real one."
                    : "An option is unknown, repeated or has no value.");
            }
        }

        return options;
    }

    private static async Task<int> ExecuteAsync(string command, Dictionary<string, string> o, ITerminal terminal)
    {
        string Need(string name) => o.TryGetValue(name, out var v) && !string.IsNullOrWhiteSpace(v) ? v : throw new UsageException($"{name} is needed.");
        bool Yes(string name) => o.TryGetValue(name, out var v) && (v == "yes" ? true : throw new UsageException($"{name} can only be yes."));

        var services = new ServiceCollection();
        services.AddLogging(); // no provider: nothing is written anywhere except the database
        services.AddHumanAccounts(_ => IdentityDatabaseLocation.Resolve(o.TryGetValue("--db", out var file) ? new Microsoft.Data.Sqlite.SqliteConnectionStringBuilder { DataSource = file, Pooling = false }.ToString() : null, null));
        services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider()); // no command reads or writes an authenticator secret, so the tool never opens the API's keys
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<ActingParty>().Id = $"operator:{Environment.UserName}";
        var db = scope.ServiceProvider.GetRequiredService<HumanIdentityDbContext>();
        await IdentityDatabase.UpgradeAsync(db);
        terminal.WriteLine($"Identity database: {db.Database.GetDbConnection().DataSource}");
        var accounts = scope.ServiceProvider.GetRequiredService<AccountService>();
        Task<HumanUser> User() => accounts.RequireAsync(Need("--email"));

        async Task Do(Func<HumanUser, Task> change, string done)
        {
            var user = await User();
            await change(user);
            terminal.WriteLine($"{user.Email}: {done}");
        }

        switch (command)
        {
            case "init-accounts":
                foreach (var (email, role) in FirstAccounts)
                {
                    if (await db.Users.AsNoTracking().SingleOrDefaultAsync(u => u.NormalizedEmail == email.ToUpperInvariant()) is { } there)
                    {
                        terminal.WriteLine($"{email}: exists already, not changed (role {there.Role ?? "none"}).");
                        continue;
                    }

                    await accounts.CreateAsync(email, role);
                    terminal.WriteLine($"{email}: created as {role}. No password yet, so nobody can sign in.");
                }

                return 0;
            case "create-account":
                var created = await accounts.CreateAsync(Need("--email"), Need("--role"));
                terminal.WriteLine($"{created.Email}: created as {created.Role}. No password yet, so nobody can sign in.");
                return 0;
            case "set-password":
                return await SetPasswordAsync(accounts, await User(), Yes("--require-change"), terminal);
            case "assign-role":
                var role2 = HumanRoles.Find(Need("--role")) ?? throw new UsageException("The roles are " + string.Join(", ", HumanRoles.All) + ".");
                await Do(u => accounts.SetRoleAsync(u, role2), $"has the role {role2} now.");
                return 0;
            case "remove-role":
                await Do(u => accounts.SetRoleAsync(u, null), "has no role now and cannot sign in.");
                return 0;
            case "grant-scope":
                long? cents = o.TryGetValue("--limit-nzd", out var limit)
                    ? decimal.TryParse(limit, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var dollars) && dollars is > 0 and < 1_000_000_000 && decimal.Round(dollars, 2) == dollars ? (long)(dollars * 100) : throw new UsageException("--limit-nzd is an amount such as 5000 or 5000.00.")
                    : null;
                await Do(u => accounts.GrantAsync(u, Need("--department"), Need("--cost-centre"), cents), "scope saved.");
                return 0;
            case "remove-scope":
                await Do(u => accounts.RemoveGrantAsync(u, Need("--department"), Need("--cost-centre")), "scope removed.");
                return 0;
            case "disable":
                await Do(u => accounts.SetDisabledAsync(u, true), "disabled. All sessions have ended.");
                return 0;
            case "enable":
                await Do(u => accounts.SetDisabledAsync(u, false), "enabled.");
                return 0;
            case "unlock":
                await Do(accounts.UnlockAsync, "unlocked.");
                return 0;
            case "reset-mfa":
                await Do(accounts.ResetSecondFactorAsync, "old authenticator data removed. All sessions have ended.");
                return 0;
            case "end-sessions":
                if (Yes("--all") == o.ContainsKey("--email"))
                {
                    throw new UsageException("Use --email ADDRESS or --all yes.");
                }

                foreach (var u in o.ContainsKey("--all") ? await db.Users.OrderBy(u => u.Email).ToListAsync() : [await User()])
                {
                    await accounts.RevokeSessionsAsync(u);
                    terminal.WriteLine($"{u.Email}: all sessions have ended.");
                }

                return 0;
            case "list":
                foreach (var u in await db.Users.AsNoTracking().OrderBy(u => u.Email).ToListAsync())
                {
                    var status = u.IsDisabled ? "disabled" : u.IsLockedOut(DateTime.UtcNow) ? "locked out" : u.PasswordHash is null ? "no password"
                        : await scope.ServiceProvider.GetRequiredService<SignInGuard>().NewDevicesPausedAsync(SignInGuard.AccountKey(u.NormalizedEmail!)) ? "active, new devices paused (unlock)" : "active";
                    terminal.WriteLine($"{u.Email}  role {u.Role ?? "none"}  {status}");
                    foreach (var g in await accounts.GrantsAsync(u))
                    {
                        terminal.WriteLine($"    {g.Department} / {g.CostCentreCode}{(g.MaxTransactionCents is { } max ? $" up to NZD {(max / 100m).ToString("N2", CultureInfo.InvariantCulture)}" : string.Empty)}");
                    }
                }

                return 0;
            default: // events
                var take = o.TryGetValue("--take", out var number) ? int.TryParse(number, NumberStyles.None, CultureInfo.InvariantCulture, out var t) && t is > 0 and <= 1000 ? t : throw new UsageException("--take is a number up to 1000.") : 50;
                var names = await db.Users.AsNoTracking().ToDictionaryAsync(u => u.Id, u => u.Email!);
                foreach (var e in (await db.SecurityEvents.AsNoTracking().OrderByDescending(e => e.Id).Take(take).ToListAsync()).AsEnumerable().Reverse())
                {
                    string Name(string? id) => id is null ? "-" : names.GetValueOrDefault(id, id);
                    terminal.WriteLine($"{e.AtUtc:u}  {e.Type}  account {Name(e.UserId)}  by {Name(e.ActorId)}  {e.Detail}");
                }

                return 0;
        }
    }

    private static async Task<int> SetPasswordAsync(AccountService accounts, HumanUser user, bool requireChange, ITerminal terminal)
    {
        terminal.WriteLine($"New password for {user.Email} ({user.Role ?? "no role"}). At least {PasswordRules.MinLength} characters with upper and lower case letters, a digit and a symbol. Nothing is shown while you type.");
        if (terminal.ReadSecret("New password: ") is not { } first)
        {
            terminal.WriteError("This command needs a real keyboard. A password from a pipe or a file is not accepted.");
            return 3;
        }

        await accounts.CheckPasswordAsync(user, first);
        if (terminal.ReadSecret("The same again: ") != first)
        {
            terminal.WriteError("The two entries are different. Nothing was changed.");
            return 1;
        }

        await accounts.SetPasswordAsync(user, first, requireChange);
        terminal.WriteLine($"{user.Email}: the password is set{(requireChange ? " and must be changed at the next sign-in" : string.Empty)}. All sessions have ended.");
        return 0;
    }
}
