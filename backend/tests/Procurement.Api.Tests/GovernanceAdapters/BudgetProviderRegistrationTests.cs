using Microsoft.Extensions.DependencyInjection;
using Procurement.Governance.Execution;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Budget;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Tests.GovernanceAdapters;

/// <summary>Starts the real API against a temporary database and checks the Phase 6.3 registration and startup seeding.</summary>
public class BudgetProviderRegistrationTests
{
    [Fact]
    public void The_budget_provider_resolves_to_the_database_implementation_exactly_once()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();

        var all = scope.ServiceProvider.GetServices<IBudgetEvidenceProvider>().ToList();

        Assert.Single(all);
        Assert.IsType<DbBudgetEvidenceProvider>(all[0]);
    }

    [Fact]
    public void The_governance_clock_is_registered_once()
    {
        using var factory = new CatalogueApiFactory();

        Assert.Single(factory.Services.GetServices<IGovernanceClock>());
        Assert.IsType<SystemGovernanceClock>(factory.Services.GetRequiredService<IGovernanceClock>());
    }

    [Fact]
    public async Task Startup_seeds_the_demo_budget_and_the_provider_reads_it()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IBudgetEvidenceProvider>();
        var asOf = BudgetSeeder.DemoPeriodStart.AddDays(30);

        var allocation = await provider.GetAllocationAsync("MFG-001", asOf, CancellationToken.None);
        var commitments = await provider.GetCommitmentsAsync("MFG-001", asOf, CancellationToken.None);

        Assert.Equal(10_000_000L, allocation!.AllocatedCents);
        Assert.Equal(3_000_000L, commitments!.CommittedCents);
    }

    [Fact]
    public async Task The_provider_can_be_used_by_the_governance_evidence_collector()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();
        var collector = new GovernanceEvidenceCollector(
            new FixedDateClock(BudgetSeeder.DemoPeriodStart.AddDays(30)),
            budgetProvider: scope.ServiceProvider.GetRequiredService<IBudgetEvidenceProvider>());
        var proposal = new Procurement.Governance.Models.GovernanceProposal(
            "run-1", "conv-1", "I need helmets", "helmets", "construction", "Safety & PPE", "MFG-001",
            1, "SKU", "Helmet", 1, "Supplier", "each", 1, 100, "NZD", 100);

        var candidate = await collector.PrepareAsync(proposal);

        Assert.True(candidate.Evidence.BudgetAllocation.IsAvailable);
        Assert.True(candidate.Evidence.BudgetCommitments.IsAvailable);
    }

    private sealed class FixedDateClock : IGovernanceClock
    {
        public FixedDateClock(DateOnly day) => UtcNow = new DateTimeOffset(day.ToDateTime(new TimeOnly(2, 0)), TimeSpan.Zero);

        public DateTimeOffset UtcNow { get; }
    }
}
