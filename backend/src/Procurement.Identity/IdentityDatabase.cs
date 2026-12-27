using Microsoft.EntityFrameworkCore;

namespace Procurement.Identity;

/// <summary>Making and upgrading the accounts' database, the same for the API and the operator tool.</summary>
public static class IdentityDatabase
{
    public static async Task UpgradeAsync(HumanIdentityDbContext db)
    {
        await db.Database.MigrateAsync();
        RestrictToOwner(db.Database.GetDbConnection().DataSource);
    }

    /// <summary>Linux and macOS: only the owner may read or write the file (SQLite gives its journal files the same rights). On Windows the folder's permissions count; see the README.</summary>
    private static void RestrictToOwner(string file)
    {
        if (!OperatingSystem.IsWindows() && File.Exists(file))
        {
            File.SetUnixFileMode(file, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
    }
}
