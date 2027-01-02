using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Tests.Identity;

/// <summary>Phase 10: the accounts' own database. The upgrade to the standard Identity tables copies data with its own SQL, so the result is compared with the model here.</summary>
public sealed class IdentityDatabaseTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("identity-db-").FullName;

    public void Dispose() => Directory.Delete(_folder, true);

    private HumanIdentityDbContext Context(string name) => new(new DbContextOptionsBuilder<HumanIdentityDbContext>().UseSqlite($"Data Source={Path.Combine(_folder, name)};Pooling=False").Options);

    private static async Task<List<string>> SchemaAsync(DbContext db)
    {
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT sql FROM sqlite_master WHERE sql IS NOT NULL AND name NOT LIKE '\\_\\_EF%' ESCAPE '\\' ORDER BY name";
        var found = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            found.Add(Comparable(System.Text.RegularExpressions.Regex.Replace(reader.GetString(0), @"\s+", " ").Trim()));
        }

        return found;
    }

    /// <summary>When SQLite rebuilds a table, the tools write its columns in alphabetical order. The order means nothing, so the parts of a table are compared as a sorted list.</summary>
    private static string Comparable(string sql)
    {
        if (!sql.StartsWith("CREATE TABLE", StringComparison.Ordinal))
        {
            return sql;
        }

        var (open, close) = (sql.IndexOf('('), sql.LastIndexOf(')'));
        var parts = new List<string>();
        var (depth, from) = (0, open + 1);
        for (var i = open + 1; i < close; i++)
        {
            depth += sql[i] == '(' ? 1 : sql[i] == ')' ? -1 : 0;
            if (depth == 0 && sql[i] == ',')
            {
                parts.Add(sql[from..i].Trim());
                from = i + 1;
            }
        }

        parts.Add(sql[from..close].Trim());
        return sql[..open] + "(" + string.Join(", ", parts.Order(StringComparer.Ordinal)) + ")";
    }

    /// <summary>The accounts of the first build of Phase 10 (its own user table) keep password, role, scope, lockout and second factor.</summary>
    [Fact]
    public async Task Accounts_in_the_earlier_tables_move_to_the_standard_ones_and_back()
    {
        await using var db = Context("old.db");
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync("20261227040000_AddHumanIdentity");
        await db.Database.ExecuteSqlRawAsync(
            "INSERT INTO \"Users\" VALUES ('u1','a@example.test','A@EXAMPLE.TEST','HASH','Approver',0,1,1,'PROTECTED','USED',3,'2027-01-01 10:00:00','STAMP','CONCURRENCY','2026-12-01 09:00:00','2026-12-02 09:00:00');" +
            "INSERT INTO \"RecoveryCodes\"(\"UserId\",\"CodeHash\") VALUES ('u1','CODE');" +
            "INSERT INTO \"AccessGrants\"(\"UserId\",\"Role\",\"Department\",\"CostCentreCode\",\"MaxTransactionCents\") VALUES ('u1','Approver','Manufacturing','*',500);");

        await IdentityDatabase.UpgradeAsync(db);

        var user = await db.Users.AsNoTracking().SingleAsync();
        Assert.Equal(("u1", "a@example.test", "A@EXAMPLE.TEST", "HASH", "Approver"), (user.Id, user.UserName, user.NormalizedUserName, user.PasswordHash, user.Role));
        Assert.Equal((true, true, true, 3, "STAMP", "USED"), (user.PasswordChangeRequired, user.TwoFactorEnabled, user.LockoutEnabled, user.AccessFailedCount, user.SecurityStamp, user.UsedCodeHashes));
        Assert.Equal(new DateTimeOffset(2027, 1, 1, 10, 0, 0, TimeSpan.Zero), user.LockoutEnd);
        var token = await db.UserTokens.AsNoTracking().SingleAsync();
        Assert.Equal(("u1", "[AspNetUserStore]", "AuthenticatorKey", "PROTECTED"), (token.UserId, token.LoginProvider, token.Name, token.Value));
        Assert.Equal("CODE", (await db.RecoveryCodes.AsNoTracking().SingleAsync()).CodeHash);
        Assert.Equal(500, (await db.AccessGrants.AsNoTracking().SingleAsync()).MaxTransactionCents);
        Assert.DoesNotContain(await SchemaAsync(db), s => s.Contains("\"Users\""));
        await db.Database.ExecuteSqlRawAsync("PRAGMA foreign_keys = 1;");
        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => db.Database.ExecuteSqlRawAsync("DELETE FROM \"AspNetUsers\";")); // the other tables point at the new one

        await migrator.MigrateAsync("20261227040000_AddHumanIdentity");
        await db.Database.OpenConnectionAsync();
        await using var command = db.Database.GetDbConnection().CreateCommand();
        command.CommandText = "SELECT \"PasswordHash\" || '|' || \"ProtectedAuthenticatorKey\" || '|' || \"LockoutEndUtc\" FROM \"Users\"";
        Assert.Equal("HASH|PROTECTED|2027-01-01 10:00:00", await command.ExecuteScalarAsync());
    }

    [Fact]
    public async Task The_migration_makes_exactly_the_tables_of_the_model()
    {
        await using var migrated = Context("migrated.db");
        await using var created = Context("created.db");
        Assert.False(migrated.Database.HasPendingModelChanges());
        await migrated.Database.MigrateAsync();
        await created.Database.EnsureCreatedAsync();

        var schema = await SchemaAsync(migrated);
        Assert.Equal((await SchemaAsync(created)).Where(s => !s.Contains("sqlite_sequence")), schema.Where(s => !s.Contains("sqlite_sequence")));
        Assert.Equal(9, schema.Count(s => s.StartsWith("CREATE TABLE", StringComparison.Ordinal) && !s.Contains("sqlite_sequence")));

        // The description that is stored inside the migration is the same as the snapshot.
        var designer = migrated.GetService<IMigrationsAssembly>().CreateMigration(migrated.GetService<IMigrationsAssembly>().Migrations.OrderBy(m => m.Key, StringComparer.Ordinal).Last().Value, "Microsoft.EntityFrameworkCore.Sqlite").TargetModel;
        var initializer = migrated.GetService<IModelRuntimeInitializer>();
        Assert.Empty(migrated.GetService<IMigrationsModelDiffer>().GetDifferences(initializer.Initialize(designer).GetRelationalModel(), migrated.GetService<IDesignTimeModel>().Model.GetRelationalModel()));

        await migrated.GetService<IMigrator>().MigrateAsync("0"); // and back
        Assert.DoesNotContain(await SchemaAsync(migrated), s => s.Contains("Users") || s.Contains("Sessions"));
    }

    [Fact]
    public async Task The_other_databases_are_not_changed_and_hold_nothing_about_accounts()
    {
        var path = Path.Combine(_folder, "procurement.db");
        await using var db = new ProcurementDbContext(new DbContextOptionsBuilder<ProcurementDbContext>().UseSqlite($"Data Source={path};Pooling=False").Options);
        await db.Database.MigrateAsync();
        Assert.Equal(5, db.Database.GetAppliedMigrations().Count()); // the procurement migrations only
        Assert.DoesNotContain(await SchemaAsync(db), s => s.Contains("PasswordHash") || s.Contains("\"Users\""));
    }

    [Fact]
    public void The_file_is_never_the_procurement_file_and_lies_beside_a_configured_one()
    {
        var procurement = $"Data Source={Path.Combine(_folder, "shop.db")}";
        Assert.Equal(Path.Combine(_folder, "shop.identity.db"), new SqliteConnectionStringBuilder(IdentityDatabaseLocation.Resolve(null, procurement)).DataSource);
        Assert.Throws<InvalidOperationException>(() => IdentityDatabaseLocation.Resolve(procurement, procurement));
        Assert.Throws<InvalidOperationException>(() => IdentityDatabaseLocation.Resolve("Data Source=:memory:", procurement));
    }

    [Fact]
    public async Task A_change_that_was_overtaken_by_another_one_is_refused()
    {
        await using var one = Context("a.db");
        await one.Database.MigrateAsync();
        one.Users.Add(new HumanUser { UserName = "a@example.test", NormalizedUserName = "A@EXAMPLE.TEST", Email = "a@example.test", NormalizedEmail = "A@EXAMPLE.TEST", SecurityStamp = "s" });
        await one.SaveChangesAsync();
        await using var two = Context("a.db");
        var (first, second) = (await one.Users.SingleAsync(), await two.Users.SingleAsync());
        var protection = new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider();
        first.IsDisabled = true;
        Assert.True((await new HumanUserStore(one, protection).UpdateAsync(first)).Succeeded);
        second.LastSignInAtUtc = DateTime.UtcNow; // a login that read the account before it was disabled
        Assert.False((await new HumanUserStore(two, protection).UpdateAsync(second)).Succeeded);
    }
}
