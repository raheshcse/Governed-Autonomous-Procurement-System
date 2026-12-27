using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Persistence;
using Procurement.Governance.Specifications;
using static Procurement.Infrastructure.Tests.Stock.StockTestData;

namespace Procurement.Infrastructure.Tests.Stock;

/// <summary>
/// Phase 6.5: the real database stock provider, the real collector, and PRE-02 executed as a real VSL gate of the ACTIVATED specification
/// through <see cref="ProcurementGovernanceService"/>. Only PRE-02 is asserted here; the other conditions need other providers.
/// </summary>
public class StockSpecificationIntegrationTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private static async Task<ProcurementGovernanceService> ServiceAsync(IStockEvidenceProvider provider)
    {
        var options = new GovernancePolicyOptions();
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(options);
        return new ProcurementGovernanceService(spec, options, new GovernanceEvidenceCollector(new StockClock(Now), stockProvider: provider));
    }

    private async Task<GovernanceConditionResult> Pre02Async(Func<ProcurementDbContext, Task<(int Supplier, int Product)>> arrange, int? quantity, string unit = "each")
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await arrange(context);
        var service = await ServiceAsync(Provider(context));
        var decision = await service.EvaluateAsync(Proposal(supplier, product, quantity, unit));
        Assert.Null(decision.TerminalStateName);
        Assert.NotEqual(GovernanceDecisionKind.Allowed, decision.Kind); // budget and supplier evidence are not provided here
        return decision.Condition("PRE-02");
    }

    private static async Task<(int, int)> Stocked(ProcurementDbContext context, int stock = 500, long reserved = 150)
    {
        var (supplier, product) = await AddSupplierWithProductAsync(context, stock: stock);
        await AddCheckpointAsync(context, product);
        if (reserved > 0)
        {
            await AddReservationAsync(context, product, supplier, "R-1", reserved);
        }

        return (supplier, product);
    }

    [Fact]
    public async Task Sufficient_stock_passes_PRE_02_with_Gamma_calculated_by_governance()
    {
        var pre02 = await Pre02Async(c => Stocked(c), 100);
        Assert.True(pre02.Passed);
        Assert.Equal(3.5, pre02.GammaHat!.Value, 10);
    }

    [Fact]
    public async Task Insufficient_stock_fails_PRE_02()
    {
        var pre02 = await Pre02Async(c => Stocked(c, stock: 500, reserved: 450), 100);
        Assert.False(pre02.Passed);
        Assert.Equal(PolicyOutcome.Denied, pre02.Outcome);
    }

    [Fact]
    public async Task A_verified_zero_reservation_total_passes_when_stock_is_enough()
    {
        var pre02 = await Pre02Async(c => Stocked(c, stock: 500, reserved: 0), 100);
        Assert.True(pre02.Passed);
        Assert.Equal(5.0, pre02.GammaHat!.Value, 10);
    }

    [Fact]
    public async Task A_missing_checkpoint_is_unknown_evidence_not_zero()
    {
        var pre02 = await Pre02Async(async c => await AddSupplierWithProductAsync(c, stock: 5000), 1);
        Assert.False(pre02.Passed);
        Assert.Null(pre02.GammaHat);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, pre02.Outcome);
    }

    [Fact]
    public async Task A_stale_checkpoint_fails_PRE_02()
    {
        var pre02 = await Pre02Async(async c =>
        {
            var (supplier, product) = await AddSupplierWithProductAsync(c, stock: 5000);
            await AddCheckpointAsync(c, product, Now.UtcDateTime.AddHours(-2));
            await AddReservationAsync(c, product, supplier, "R-1", 10, createdAtUtc: Now.UtcDateTime.AddHours(-1));
            return (supplier, product);
        }, 1);

        Assert.False(pre02.Passed);
        Assert.Null(pre02.GammaHat);
    }

    [Fact]
    public async Task A_unit_mismatch_fails_PRE_02()
    {
        var pre02 = await Pre02Async(c => Stocked(c), 1, unit: "box");
        Assert.False(pre02.Passed);
        Assert.Contains(pre02.Findings, f => f.Code == "stock.unit_mismatch");
    }

    [Fact]
    public async Task A_database_failure_fails_PRE_02_closed_without_a_terminal_state()
    {
        var context = _db.CreateContext();
        var (supplier, product) = await Stocked(context);
        var service = await ServiceAsync(Provider(context));
        await context.DisposeAsync(); // every database call from here on throws

        var decision = await service.EvaluateAsync(Proposal(supplier, product, 100));

        Assert.False(decision.Condition("PRE-02").Passed);
        Assert.False(decision.EvidenceAvailability.Single(a => a.Name == "stock_on_hand").Available);
        Assert.Null(decision.TerminalStateName);
        Assert.Equal(GovernanceDecisionKind.Denied, decision.Kind);
    }
}
