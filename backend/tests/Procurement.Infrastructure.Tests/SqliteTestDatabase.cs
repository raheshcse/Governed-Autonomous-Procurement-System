using Microsoft.EntityFrameworkCore;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Tests;

/// <summary>
/// A throw-away SQLite database in the temp folder, created by running the REAL EF Core migrations.
/// Each test gets its own file, which is deleted afterwards. Nothing here touches backend/data.
/// </summary>
public sealed class SqliteTestDatabase : IDisposable
{
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"procurement-test-{Guid.NewGuid():N}.db");
    private readonly DbContextOptions<ProcurementDbContext> _options;

    public SqliteTestDatabase()
    {
        _options = new DbContextOptionsBuilder<ProcurementDbContext>()
            .UseSqlite($"Data Source={_path};Pooling=False")
            .Options;

        using var context = CreateContext();
        context.Database.Migrate();
    }

    public ProcurementDbContext CreateContext() => new(_options);

    public void Dispose()
    {
        try
        {
            File.Delete(_path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp file is harmless.
        }
    }
}
