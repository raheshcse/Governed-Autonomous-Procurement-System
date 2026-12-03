using Microsoft.EntityFrameworkCore;
using Procurement.Infrastructure.Persistence;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Catalogue;

public static class DatabaseStartup
{
    /// <summary>
    /// Runs when the API starts. Both steps are safe to repeat and can be switched off in configuration:
    ///   Startup:ApplyMigrations  (default true)  creates or updates the database schema.
    ///   Startup:SeedSampleData   (default true)  adds any missing sample catalogue rows (never edits or deletes).
    /// </summary>
    public static async Task InitialiseDatabaseAsync(this WebApplication app)
    {
        var applyMigrations = app.Configuration.GetValue("Startup:ApplyMigrations", true);
        var seedSampleData = app.Configuration.GetValue("Startup:SeedSampleData", true);
        if (!applyMigrations && !seedSampleData)
        {
            return;
        }

        using var scope = app.Services.CreateScope();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("DatabaseStartup");

        if (applyMigrations)
        {
            var db = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
            await db.Database.MigrateAsync();
        }

        if (seedSampleData)
        {
            var seeder = scope.ServiceProvider.GetRequiredService<CatalogueSeeder>();
            var result = await seeder.SeedAsync();
            logger.LogInformation(
                "Sample catalogue seeding finished. Added: {Suppliers} suppliers, {Categories} categories, {Definitions} attribute definitions, {Products} products.",
                result.SuppliersAdded, result.CategoriesAdded, result.AttributeDefinitionsAdded, result.ProductsAdded);
        }
    }
}
