using Microsoft.Extensions.DependencyInjection;
using Procurement.Governance.Execution;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Budget;
using Procurement.Infrastructure.Persistence;
using Procurement.Infrastructure.Stock;

namespace Procurement.Api.Tests.GovernanceAdapters;

/// <summary>Starts the real API against a temporary database and checks the Phase 6.4 registration and startup seeding.</summary>
public class StockProviderRegistrationTests
{
    [Fact]
    public void The_stock_provider_resolves_to_the_database_implementation_exactly_once()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();

        var all = scope.ServiceProvider.GetServices<IStockEvidenceProvider>().ToList();

        Assert.Single(all);
        Assert.IsType<DbStockEvidenceProvider>(all[0]);
    }

    [Fact]
    public void The_budget_provider_registration_is_still_valid_next_to_the_stock_provider()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();

        var budget = scope.ServiceProvider.GetServices<IBudgetEvidenceProvider>().ToList();

        Assert.Single(budget);
        Assert.IsType<DbBudgetEvidenceProvider>(budget[0]);
        Assert.Single(scope.ServiceProvider.GetServices<IGovernanceClock>());
    }

    [Fact]
    public void The_stock_provider_is_scoped_to_the_request()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();

        var first = scope.ServiceProvider.GetRequiredService<IStockEvidenceProvider>();
        var second = scope.ServiceProvider.GetRequiredService<IStockEvidenceProvider>();

        Assert.Same(first, second);
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ProcurementDbContext>());
    }

    [Fact]
    public async Task Startup_seeds_the_simulated_reservations_and_the_provider_reads_them()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
        var paper = context.Products.Single(p => p.Sku == "OFF-PAPER-A4-500");
        var provider = scope.ServiceProvider.GetRequiredService<IStockEvidenceProvider>();

        var onHand = await provider.GetOnHandAsync(paper.SupplierId, paper.Id, CancellationToken.None);
        var reserved = await provider.GetReservationsAsync(paper.SupplierId, paper.Id, CancellationToken.None);

        Assert.Equal(420L, onHand!.OnHandQuantity);
        Assert.Equal(150L, reserved!.ReservedQuantity);
    }

    [Fact]
    public async Task The_provider_works_with_the_governance_evidence_collector()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
        var paper = context.Products.Single(p => p.Sku == "OFF-PAPER-A4-500");
        var collector = new GovernanceEvidenceCollector(
            scope.ServiceProvider.GetRequiredService<IGovernanceClock>(),
            stockProvider: scope.ServiceProvider.GetRequiredService<IStockEvidenceProvider>());
        var proposal = new Procurement.Governance.Models.GovernanceProposal(
            "run-1", "conv-1", "I need paper", "paper", "construction", "Office Supplies", "MFG-001",
            paper.Id, paper.Sku, paper.Name, paper.SupplierId, "Supplier", paper.UnitOfMeasure, 100, 899, "NZD", 89_900);

        var candidate = await collector.PrepareAsync(proposal);

        Assert.True(candidate.Evidence.StockOnHand.IsAvailable);
        Assert.True(candidate.Evidence.StockReservations.IsAvailable);
    }
}
