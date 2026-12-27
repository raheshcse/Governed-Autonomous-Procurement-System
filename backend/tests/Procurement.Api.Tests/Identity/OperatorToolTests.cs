using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Procurement.Identity;
using Procurement.IdentityAdmin;

namespace Procurement.Api.Tests.Identity;

/// <summary>Phase 10: the operator tool. The keyboard is replaced by a list of answers; everything else is real.</summary>
public sealed class OperatorToolTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("identity-tool-").FullName;

    private string Db => Path.Combine(_folder, "identity.db");

    public void Dispose() => Directory.Delete(_folder, true);

    private sealed class Screen(params string?[] typed) : ITerminal
    {
        private readonly Queue<string?> _typed = new(typed);

        public List<string> Lines { get; } = [];

        public string Text => string.Join('\n', Lines);

        public int Prompts { get; private set; }

        public void WriteLine(string text) => Lines.Add(text);

        public void WriteError(string text) => Lines.Add(text);

        public string? ReadSecret(string prompt)
        {
            Prompts++;
            return _typed.Dequeue();
        }
    }

    private async Task<(int Exit, Screen Screen)> RunAsync(string command, params string?[] typed)
    {
        var screen = new Screen(typed);
        return (await Commands.RunAsync([.. command.Split(' ', StringSplitOptions.RemoveEmptyEntries), "--db", Db], screen), screen);
    }

    private async Task<T> ReadAsync<T>(Func<HumanIdentityDbContext, Task<T>> read)
    {
        await using var db = new HumanIdentityDbContext(new DbContextOptionsBuilder<HumanIdentityDbContext>().UseSqlite($"Data Source={Db};Pooling=False").Options);
        return await read(db);
    }

    [Fact]
    public async Task The_four_first_accounts_get_their_role_and_no_password_and_a_second_run_changes_nothing()
    {
        Assert.Equal(0, (await RunAsync("init-accounts")).Exit);

        var users = await ReadAsync(db => db.Users.OrderBy(u => u.Email).ToListAsync());
        Assert.Equal([("administrator@gmail.com", "Administrator"), ("approver@gmail.com", "Approver"), ("auditor@gmail.com", "Auditor"), ("requester@gmail.com", "Requester")], users.Select(u => (u.Email, u.Role!)));
        Assert.All(users, u => Assert.Null(u.PasswordHash));
        Assert.Equal(0, await ReadAsync(db => db.AccessGrants.CountAsync())); // no authority that nobody decided

        var password = TestSignIn.NewPassword();
        Assert.Equal(0, (await RunAsync("set-password --email auditor@gmail.com", password, password)).Exit);
        var before = await ReadAsync(db => db.Users.Select(u => u.ConcurrencyStamp + u.PasswordHash).OrderBy(x => x).ToListAsync());
        var (exit, screen) = await RunAsync("init-accounts");
        Assert.Equal(0, exit);
        Assert.Contains("exists already, not changed", screen.Text);
        Assert.Equal(before, await ReadAsync(db => db.Users.Select(u => u.ConcurrencyStamp + u.PasswordHash).OrderBy(x => x).ToListAsync()));
    }

    [Fact]
    public async Task A_password_is_typed_twice_stored_only_as_a_hash_and_never_shown()
    {
        await RunAsync("init-accounts");
        var password = TestSignIn.NewPassword();

        var (exit, screen) = await RunAsync("set-password --email requester@gmail.com --require-change yes", password, password);

        Assert.Equal((0, 2), (exit, screen.Prompts));
        Assert.DoesNotContain(password, screen.Text);
        Assert.Contains("the password is set", screen.Text);
        var user = await ReadAsync(db => db.Users.SingleAsync(u => u.Email == "requester@gmail.com"));
        Assert.True(user.PasswordChangeRequired);
        Assert.NotNull(user.PasswordHash);
        Assert.DoesNotContain(password, System.Text.Encoding.Latin1.GetString(File.ReadAllBytes(Db)));
        var recorded = await ReadAsync(db => db.SecurityEvents.OrderByDescending(e => e.Id).FirstAsync());
        Assert.Equal(("PasswordReset", $"operator:{Environment.UserName}", null), (recorded.Type, recorded.ActorId, recorded.Detail));
    }

    [Fact]
    public async Task Nothing_changes_when_the_entries_differ_the_password_is_weak_or_there_is_no_keyboard()
    {
        await RunAsync("init-accounts");
        var password = TestSignIn.NewPassword();
        Assert.Equal(1, (await RunAsync("set-password --email requester@gmail.com", password, password + "x")).Exit);
        var (weak, screen) = await RunAsync("set-password --email requester@gmail.com", "weak-one");
        Assert.Equal(1, weak);
        Assert.DoesNotContain("weak-one", screen.Text);
        Assert.Equal(3, (await RunAsync("set-password --email requester@gmail.com", (string?)null)).Exit);
        Assert.Equal(1, (await RunAsync("set-password --email nobody@gmail.com", password, password)).Exit);
        Assert.Null(await ReadAsync(db => db.Users.Where(u => u.Email == "requester@gmail.com").Select(u => u.PasswordHash).SingleAsync()));
    }

    [Theory]
    [InlineData("set-password --email requester@gmail.com --password Hidden-Word-1")]
    [InlineData("set-password --email requester@gmail.com Hidden-Word-1")]
    [InlineData("Hidden-Word-1")]
    [InlineData("list Hidden-Word-1 x")]
    [InlineData("init-accounts --password Hidden-Word-1")]
    public async Task A_password_on_the_command_line_is_refused_and_not_repeated(string command)
    {
        var (exit, screen) = await RunAsync(command);
        Assert.Equal((2, 0), (exit, screen.Prompts));
        Assert.DoesNotContain("Hidden-Word-1", screen.Text);
        Assert.False(File.Exists(Db));
    }

    [Fact]
    public async Task Roles_scopes_status_and_events_can_be_managed_without_touching_the_database_by_hand()
    {
        await RunAsync("init-accounts");
        foreach (var command in new[]
        {
            "grant-scope --email approver@gmail.com --department Manufacturing --cost-centre MFG-001 --limit-nzd 5000.50", "grant-scope --email requester@gmail.com --department Manufacturing --cost-centre *",
            "disable --email auditor@gmail.com", "enable --email auditor@gmail.com", "unlock --email auditor@gmail.com", "reset-mfa --email approver@gmail.com", "end-sessions --all yes",
            "create-account --email second.admin@gmail.com --role administrator", "remove-role --email second.admin@gmail.com", "assign-role --email second.admin@gmail.com --role Auditor", "remove-scope --email requester@gmail.com --department Manufacturing --cost-centre *",
        })
        {
            var (exit, screen) = await RunAsync(command);
            Assert.True(exit == 0, command + ": " + screen.Text);
        }

        Assert.Equal(500_050, await ReadAsync(db => db.AccessGrants.Select(g => g.MaxTransactionCents).SingleAsync()));
        Assert.Contains("up to NZD 5,000.50", (await RunAsync("list")).Screen.Text);
        Assert.Contains("ScopeGranted  account approver@gmail.com  by operator:", (await RunAsync("events --take 100")).Screen.Text);
        Assert.Equal(1, (await RunAsync("create-account --email approver@gmail.com --role Approver")).Exit);
        foreach (var wrong in new[] { "grant-scope --email approver@gmail.com --department X --cost-centre Y --limit-nzd -5", "assign-role --email approver@gmail.com --role Boss", "end-sessions", "set-password", "events --take many", "set-password --email approver@gmail.com --require-change no" })
        {
            Assert.Equal(2, (await RunAsync(wrong)).Exit);
        }
    }

    [Fact]
    public async Task A_file_that_is_not_a_database_gives_no_details_of_the_error()
    {
        await File.WriteAllTextAsync(Db, "this is not a database, it is a text that is long enough to be read as one ................................................................");
        var (exit, screen) = await RunAsync("list");
        Assert.Equal(4, exit);
        Assert.DoesNotContain(" at ", screen.Text);
        SqliteConnection.ClearAllPools();
    }
}
