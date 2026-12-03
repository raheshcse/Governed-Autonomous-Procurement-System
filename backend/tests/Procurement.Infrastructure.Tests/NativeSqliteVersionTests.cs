using Microsoft.EntityFrameworkCore;

namespace Procurement.Infrastructure.Tests;

/// <summary>
/// Checks the native SQLite engine that is REALLY loaded at run time, not just the package number.
/// CVE-2025-6965 is fixed in SQLite 3.50.2, so anything older is a failure.
/// </summary>
public class NativeSqliteVersionTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    [Fact]
    public void Native_sqlite_engine_is_at_least_3_50_2()
    {
        using var context = _db.CreateContext();
        var connection = context.Database.GetDbConnection();
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT sqlite_version()";
        var text = Convert.ToString(command.ExecuteScalar())!;

        Assert.True(Version.Parse(text) >= new Version(3, 50, 2), $"Native SQLite is {text}, expected 3.50.2 or newer.");
    }
}
