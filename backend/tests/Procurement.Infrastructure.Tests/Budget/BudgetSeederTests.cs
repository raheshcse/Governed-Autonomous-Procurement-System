using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Seeding;
using static Procurement.Infrastructure.Tests.Budget.BudgetTestData;

namespace Procurement.Infrastructure.Tests.Budget;

public class BudgetSeederTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private async Task<BudgetSeedResult> SeedAsync()
    {
        await using var context = _db.CreateContext();
        return await new BudgetSeeder(context).SeedAsync();
    }

    [Fact]
    public async Task First_run_adds_the_demonstration_allocations_and_commitments()
    {
        var result = await SeedAsync();

        Assert.Equal(2, result.AllocationsAdded);
        Assert.Equal(3, result.CommitmentsAdded);
        Assert.Equal(5, result.TotalAdded);
    }

    [Fact]
    public async Task Running_it_again_adds_nothing()
    {
        await SeedAsync();
        var second = await SeedAsync();

        Assert.Equal(0, second.TotalAdded);
        await using var context = _db.CreateContext();
        Assert.Equal(2, await context.BudgetAllocations.CountAsync());
        Assert.Equal(3, await context.BudgetCommitments.CountAsync());
    }

    [Fact]
    public async Task Manufacturing_demo_has_100000_allocated_30000_committed_and_70000_remaining()
    {
        await SeedAsync();
        await using var context = _db.CreateContext();
        var provider = Provider(context);
        var asOf = BudgetSeeder.DemoPeriodStart.AddDays(30);

        var allocation = await provider.GetAllocationAsync("MFG-001", asOf, CancellationToken.None);
        var commitments = await provider.GetCommitmentsAsync("MFG-001", asOf, CancellationToken.None);

        Assert.Equal(10_000_000L, allocation!.AllocatedCents);
        Assert.Equal(3_000_000L, commitments!.CommittedCents); // the cancelled 500,000 item is ignored
        Assert.Equal(7_000_000L, allocation.AllocatedCents - commitments.CommittedCents);
    }

    [Fact]
    public async Task Second_department_demo_is_a_verified_zero_commitment_balance()
    {
        await SeedAsync();
        await using var context = _db.CreateContext();
        var asOf = BudgetSeeder.DemoPeriodStart.AddDays(30);

        var allocation = await Provider(context).GetAllocationAsync("MNT-001", asOf, CancellationToken.None);
        var commitments = await Provider(context).GetCommitmentsAsync("MNT-001", asOf, CancellationToken.None);

        Assert.Equal(5_000_000L, allocation!.AllocatedCents);
        Assert.Equal(0L, commitments!.CommittedCents);
    }

    [Fact]
    public async Task A_user_modified_allocation_is_never_overwritten()
    {
        await SeedAsync();
        await using (var context = _db.CreateContext())
        {
            var allocation = await context.BudgetAllocations.SingleAsync(a => a.CostCentreCode == "MFG-001");
            allocation.AllocatedCents = 123;
            allocation.IsActive = false;
            await context.SaveChangesAsync();
        }

        var again = await SeedAsync();

        Assert.Equal(0, again.TotalAdded);
        await using var check = _db.CreateContext();
        var stored = await check.BudgetAllocations.AsNoTracking().SingleAsync(a => a.CostCentreCode == "MFG-001");
        Assert.Equal(123L, stored.AllocatedCents);
        Assert.False(stored.IsActive);
    }

    [Fact]
    public async Task A_deleted_or_edited_commitment_is_never_put_back_or_changed()
    {
        await SeedAsync();
        await using (var context = _db.CreateContext())
        {
            var removed = await context.BudgetCommitments.SingleAsync(c => c.Reference == "DEMO-COMMIT-001");
            context.BudgetCommitments.Remove(removed);
            var edited = await context.BudgetCommitments.SingleAsync(c => c.Reference == "DEMO-COMMIT-002");
            edited.Status = BudgetCommitmentStatus.Released;
            await context.SaveChangesAsync();
        }

        await SeedAsync();

        await using var check = _db.CreateContext();
        Assert.Equal(2, await check.BudgetCommitments.CountAsync());
        Assert.Equal(BudgetCommitmentStatus.Released, (await check.BudgetCommitments.SingleAsync(c => c.Reference == "DEMO-COMMIT-002")).Status);
    }

    [Fact]
    public async Task Existing_user_allocations_for_other_cost_centres_are_left_alone()
    {
        await using (var context = _db.CreateContext())
        {
            await AddAllocationAsync(context, "ABC-9", "Sales", 777);
        }

        await SeedAsync();

        await using var check = _db.CreateContext();
        Assert.Equal(3, await check.BudgetAllocations.CountAsync());
        Assert.Equal(777L, (await check.BudgetAllocations.AsNoTracking().SingleAsync(a => a.CostCentreCode == "ABC-9")).AllocatedCents);
    }

    [Fact]
    public async Task Seeding_does_not_touch_the_catalogue_tables()
    {
        await SeedAsync();
        await using var context = _db.CreateContext();

        Assert.Equal(0, await context.Suppliers.CountAsync());
        Assert.Equal(0, await context.Products.CountAsync());
    }
}
