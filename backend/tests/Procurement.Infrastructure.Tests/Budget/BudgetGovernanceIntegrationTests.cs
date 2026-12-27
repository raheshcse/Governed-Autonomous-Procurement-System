using Microsoft.EntityFrameworkCore;
using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using static Procurement.Infrastructure.Tests.Budget.BudgetTestData;

namespace Procurement.Infrastructure.Tests.Budget;

/// <summary>
/// The real database provider feeding the real Phase 6.2 collector and the real PRE-01 policy. This shows that the provider supplies
/// exactly what PRE-01 needs, and that the remaining budget and Gamma are calculated once, in Governance.
/// </summary>
public class BudgetGovernanceIntegrationTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private static GovernanceEvidenceCollector Collector(Procurement.Infrastructure.Persistence.ProcurementDbContext context, DateTimeOffset? now = null) =>
        new(new FixedClock(now ?? Now), budgetProvider: Provider(context, now));

    private static PolicyResult Pre01(GovernanceCandidate candidate) =>
        new BudgetHeadroomPolicy(new GovernancePolicyOptions()).Evaluate(candidate);

    [Fact]
    public async Task Manufacturing_example_gives_remaining_70000_and_passes_for_a_small_order()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context, "MFG-001", "Manufacturing", 10_000_000);
        await AddCommitmentAsync(context, id, "PO-1", 3_000_000);
        var proposal = Proposal("MFG-001", 1_000_000); // NZ$10,000

        var candidate = await Collector(context).PrepareAsync(proposal);
        var result = Pre01(candidate);

        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.Equal("7000000", result.Evidence["remainingBudgetCents"]);
        Assert.Equal(7.0, result.GammaHat);
    }

    [Fact]
    public async Task Remaining_budget_equals_allocated_minus_commitments_for_several_amounts()
    {
        foreach (var (allocated, committed) in new[] { (10_000_000L, 0L), (10_000_000L, 3_000_000L), (123_456_789L, 23_456_789L) })
        {
            using var db = new SqliteTestDatabase();
            await using var context = db.CreateContext();
            var id = await AddAllocationAsync(context, allocatedCents: allocated);
            if (committed > 0)
            {
                await AddCommitmentAsync(context, id, "PO-1", committed);
            }

            var candidate = await Collector(context).PrepareAsync(Proposal("MFG-001", 100_000));
            var result = Pre01(candidate);

            Assert.Equal((allocated - committed).ToString(System.Globalization.CultureInfo.InvariantCulture), result.Evidence["remainingBudgetCents"]);
        }
    }

    [Fact]
    public async Task Fully_committed_budget_is_denied_by_PRE_01()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context, allocatedCents: 1_000_000);
        await AddCommitmentAsync(context, id, "PO-1", 1_000_000);

        var result = Pre01(await Collector(context).PrepareAsync(Proposal("MFG-001", 100)));

        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.Equal("0", result.Evidence["remainingBudgetCents"]);
    }

    [Fact]
    public async Task Over_committed_budget_keeps_its_negative_remaining_and_is_denied()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context, allocatedCents: 1_000_000);
        await AddCommitmentAsync(context, id, "PO-1", 1_400_000);

        var result = Pre01(await Collector(context).PrepareAsync(Proposal("MFG-001", 100)));

        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.Equal("-400000", result.Evidence["remainingBudgetCents"]);
        Assert.True(result.HasFinding("budget.no_remaining_budget"));
    }

    [Fact]
    public async Task Exactly_1_10_headroom_from_database_evidence_is_denied_and_just_above_is_allowed()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context, allocatedCents: 2_100_000);
        await AddCommitmentAsync(context, id, "PO-1", 1_000_000); // remaining 1,100,000

        Assert.Equal(PolicyOutcome.Denied, Pre01(await Collector(context).PrepareAsync(Proposal("MFG-001", 1_000_000))).Outcome);
        Assert.Equal(PolicyOutcome.Allowed, Pre01(await Collector(context).PrepareAsync(Proposal("MFG-001", 999_999))).Outcome);
    }

    [Fact]
    public async Task Unknown_commitments_make_PRE_01_fail_closed_and_not_pass_as_zero()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, commitmentsVerified: false);

        var result = Pre01(await Collector(context).PrepareAsync(Proposal("MFG-001", 100)));

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.commitments_unknown"));
    }

    [Fact]
    public async Task Missing_allocation_makes_PRE_01_fail_closed()
    {
        await using var context = _db.CreateContext();

        var candidate = await Collector(context).PrepareAsync(Proposal("MFG-001", 100));

        Assert.False(candidate.Evidence.BudgetAllocation.IsAvailable);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, Pre01(candidate).Outcome);
    }

    [Fact]
    public async Task An_allocation_for_another_cost_centre_is_never_used()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, "MNT-001", "Maintenance", 999_999_999);

        var candidate = await Collector(context).PrepareAsync(Proposal("MFG-001", 100));

        Assert.False(candidate.Evidence.BudgetAllocation.IsAvailable);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, Pre01(candidate).Outcome);
    }

    [Fact]
    public async Task Non_NZD_allocation_fails_closed_in_governance()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, currency: "USD");

        var result = Pre01(await Collector(context).PrepareAsync(Proposal("MFG-001", 100)));

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.allocation_currency_mismatch"));
    }

    [Fact]
    public async Task Commitment_currency_mismatch_fails_closed_in_governance()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", 100, currency: "USD");

        var result = Pre01(await Collector(context).PrepareAsync(Proposal("MFG-001", 100)));

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget.commitments_unknown"));
    }

    [Fact]
    public async Task Evidence_that_is_too_old_when_the_policy_runs_is_stale()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context);
        var candidate = await Collector(context).PrepareAsync(Proposal("MFG-001", 100));

        // Evaluate the same evidence 10 minutes later: commitments (5 minute limit) are stale, the allocation (24 hour limit) is not.
        var later = candidate with { EvaluatedAt = Now.AddMinutes(10) };
        var result = Pre01(later);

        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("budget_commitments.stale"));
        Assert.False(result.HasFinding("budget_allocation.stale"));
    }

    [Fact]
    public async Task Database_failure_becomes_unavailable_evidence_with_the_exception_type_only()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context);
        await context.Database.ExecuteSqlRawAsync("DROP TABLE BudgetCommitments");
        await context.Database.ExecuteSqlRawAsync("DROP TABLE BudgetAllocations");

        await using var fresh = _db.CreateContext();
        var candidate = await Collector(fresh).PrepareAsync(Proposal("MFG-001", 100));

        Assert.False(candidate.Evidence.BudgetAllocation.IsAvailable);
        Assert.Contains("provider failed", candidate.Evidence.BudgetAllocation.UnavailableReason);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, Pre01(candidate).Outcome);
    }

    [Fact]
    public async Task Collector_without_a_budget_provider_still_fails_closed()
    {
        var candidate = await new GovernanceEvidenceCollector(new FixedClock(Now)).PrepareAsync(Proposal("MFG-001", 100));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, Pre01(candidate).Outcome);
    }
}
