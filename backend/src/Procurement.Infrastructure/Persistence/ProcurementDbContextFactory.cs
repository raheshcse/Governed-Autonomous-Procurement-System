using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Procurement.Infrastructure.Persistence;

/// <summary>
/// Used only by the EF Core command-line tools (for example 'dotnet ef migrations add').
/// It tells them how to build a ProcurementDbContext without having to start the whole web API.
/// </summary>
public class ProcurementDbContextFactory : IDesignTimeDbContextFactory<ProcurementDbContext>
{
    public ProcurementDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<ProcurementDbContext>()
            .UseSqlite($"Data Source={DatabasePathResolver.ResolveDefaultDatabasePath()}")
            .Options;

        return new ProcurementDbContext(options);
    }
}
