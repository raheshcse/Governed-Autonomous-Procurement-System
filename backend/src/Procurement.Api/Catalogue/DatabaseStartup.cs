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

            // Phase 6.3: demonstration budget allocations and commitments (insert-only, never overwrites).
            var budgetSeeder = scope.ServiceProvider.GetRequiredService<BudgetSeeder>();
            var budgetResult = await budgetSeeder.SeedAsync();
            logger.LogInformation(
                "Demonstration budget seeding finished. Added: {Allocations} allocations, {Commitments} commitments.",
                budgetResult.AllocationsAdded, budgetResult.CommitmentsAdded);

            // Phase 6.4: SIMULATED demonstration stock reservations on existing products (insert-only, never overwrites).
            var stockSeeder = scope.ServiceProvider.GetRequiredService<StockReservationSeeder>();
            var stockResult = await stockSeeder.SeedAsync();
            logger.LogInformation(
                "Demonstration stock reservation seeding finished. Added: {Checkpoints} checkpoints, {Reservations} reservations ({Missing} demo products not found).",
                stockResult.CheckpointsAdded, stockResult.ReservationsAdded, stockResult.ProductsNotFound);
        }
    }
}
