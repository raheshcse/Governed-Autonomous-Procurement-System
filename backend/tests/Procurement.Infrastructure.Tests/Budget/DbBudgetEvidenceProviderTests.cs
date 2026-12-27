using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Enums;
using static Procurement.Infrastructure.Tests.Budget.BudgetTestData;

namespace Procurement.Infrastructure.Tests.Budget;

/// <summary>Tests the real provider against a real (temporary) SQLite database built from the real migrations.</summary>
public class DbBudgetEvidenceProviderTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    // ---------- allocation matching ----------

    [Fact]
    public async Task Returns_the_allocation_for_the_cost_centre()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context);

        var evidence = await Provider(context).GetAllocationAsync("MFG-001", Today, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Equal("MFG-001", evidence!.CostCentreCode);
        Assert.Equal(10_000_000L, evidence.AllocatedCents);
        Assert.Equal("NZD", evidence.Currency);
        Assert.Equal(PeriodStart, evidence.PeriodStart);
        Assert.Equal(PeriodEnd, evidence.PeriodEnd);
    }

    [Fact]
    public async Task Cost_centre_matching_ignores_case_and_surrounding_spaces()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, costCentre: "MFG-001");

        var evidence = await Provider(context).GetAllocationAsync("  mfg-001 ", Today, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Equal(10_000_000L, evidence!.AllocatedCents);
    }

    [Fact]
    public async Task Supports_multiple_departments_and_cost_centres_and_never_mixes_them()
    {
        await using var context = _db.CreateContext();
        var mfg = await AddAllocationAsync(context, "MFG-001", "Manufacturing", 10_000_000);
        var mnt = await AddAllocationAsync(context, "MNT-001", "Maintenance", 5_000_000);
        var mfg2 = await AddAllocationAsync(context, "MFG-002", "Manufacturing", 2_000_000);
        await AddCommitmentAsync(context, mfg, "PO-1", 3_000_000);
        await AddCommitmentAsync(context, mnt, "PO-2", 700_000);
        await AddCommitmentAsync(context, mfg2, "PO-3", 100_000);
        var provider = Provider(context);

        var a1 = await provider.GetAllocationAsync("MFG-001", Today, CancellationToken.None);
        var a2 = await provider.GetAllocationAsync("MNT-001", Today, CancellationToken.None);
        var a3 = await provider.GetAllocationAsync("MFG-002", Today, CancellationToken.None);
        var c1 = await provider.GetCommitmentsAsync("MFG-001", Today, CancellationToken.None);
        var c2 = await provider.GetCommitmentsAsync("MNT-001", Today, CancellationToken.None);
        var c3 = await provider.GetCommitmentsAsync("MFG-002", Today, CancellationToken.None);

        Assert.Equal(new long?[] { 10_000_000, 5_000_000, 2_000_000 }, new[] { a1!.AllocatedCents, a2!.AllocatedCents, a3!.AllocatedCents });
        Assert.Equal(new long?[] { 3_000_000, 700_000, 100_000 }, new[] { c1!.CommittedCents, c2!.CommittedCents, c3!.CommittedCents });
    }

    [Fact]
    public async Task Unknown_cost_centre_gives_no_evidence()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context);
        var provider = Provider(context);

        Assert.Null(await provider.GetAllocationAsync("NOPE-1", Today, CancellationToken.None));
        Assert.Null(await provider.GetCommitmentsAsync("NOPE-1", Today, CancellationToken.None));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public async Task Blank_cost_centre_gives_no_evidence(string code)
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context);

        Assert.Null(await Provider(context).GetAllocationAsync(code, Today, CancellationToken.None));
    }

    [Fact]
    public async Task Inactive_allocation_gives_no_evidence()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, isActive: false);

        Assert.Null(await Provider(context).GetAllocationAsync("MFG-001", Today, CancellationToken.None));
        Assert.Null(await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None));
    }

    [Fact]
    public async Task Expired_or_not_yet_started_allocation_gives_no_evidence()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, "OLD-1", start: new DateOnly(2025, 4, 1), end: new DateOnly(2026, 3, 31));
        await AddAllocationAsync(context, "NEW-1", start: new DateOnly(2027, 4, 1), end: new DateOnly(2028, 3, 31));
        var provider = Provider(context);

        Assert.Null(await provider.GetAllocationAsync("OLD-1", Today, CancellationToken.None));
        Assert.Null(await provider.GetAllocationAsync("NEW-1", Today, CancellationToken.None));
    }

    [Fact]
    public async Task First_and_last_day_of_the_period_are_inside_it()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context);
        var provider = Provider(context);

        Assert.NotNull(await provider.GetAllocationAsync("MFG-001", PeriodStart, CancellationToken.None));
        Assert.NotNull(await provider.GetAllocationAsync("MFG-001", PeriodEnd, CancellationToken.None));
        Assert.Null(await provider.GetAllocationAsync("MFG-001", PeriodStart.AddDays(-1), CancellationToken.None));
        Assert.Null(await provider.GetAllocationAsync("MFG-001", PeriodEnd.AddDays(1), CancellationToken.None));
    }

    [Fact]
    public async Task Two_active_allocations_covering_the_date_are_ambiguous_and_give_no_evidence()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, "MFG-001", start: new DateOnly(2026, 1, 1), end: new DateOnly(2026, 12, 31));
        await AddAllocationAsync(context, "MFG-001", start: new DateOnly(2026, 6, 1), end: new DateOnly(2027, 5, 31), allocatedCents: 99);
        var provider = Provider(context);

        Assert.Null(await provider.GetAllocationAsync("MFG-001", Today, CancellationToken.None));
        Assert.Null(await provider.GetCommitmentsAsync("MFG-001", Today, CancellationToken.None));
    }

    [Fact]
    public async Task Two_allocations_where_only_one_covers_the_date_are_not_ambiguous()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, "MFG-001", start: new DateOnly(2025, 4, 1), end: new DateOnly(2026, 3, 31), allocatedCents: 1);
        await AddAllocationAsync(context, "MFG-001", allocatedCents: 7_000_000);

        var evidence = await Provider(context).GetAllocationAsync("MFG-001", Today, CancellationToken.None);

        Assert.Equal(7_000_000L, evidence!.AllocatedCents);
    }

    [Fact]
    public async Task Non_NZD_allocation_is_reported_with_its_real_currency_so_governance_can_reject_it()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, currency: "USD");

        var evidence = await Provider(context).GetAllocationAsync("MFG-001", Today, CancellationToken.None);

        Assert.Equal("USD", evidence!.Currency);
    }

    [Fact]
    public async Task Blank_allocation_currency_is_reported_as_missing_and_commitments_become_unknown()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, currency: "");
        var provider = Provider(context);

        Assert.Null((await provider.GetAllocationAsync("MFG-001", Today, CancellationToken.None))!.Currency);
        Assert.Null((await provider.GetCommitmentsAsync("MFG-001", Today, CancellationToken.None))!.CommittedCents);
    }

    // ---------- commitments ----------

    [Fact]
    public async Task Sums_the_committed_commitments_of_the_allocation()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", 1_800_000);
        await AddCommitmentAsync(context, id, "PO-2", 1_200_000);

        var evidence = await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None);

        Assert.Equal(3_000_000L, evidence!.CommittedCents);
        Assert.Equal("NZD", evidence.Currency);
        Assert.Equal("MFG-001", evidence.CostCentreCode);
    }

    [Fact]
    public async Task Released_and_cancelled_commitments_do_not_reduce_the_budget()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", 1_000_000);
        await AddCommitmentAsync(context, id, "PO-2", 5_000_000, BudgetCommitmentStatus.Released);
        await AddCommitmentAsync(context, id, "PO-3", 9_000_000, BudgetCommitmentStatus.Cancelled);

        var evidence = await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None);

        Assert.Equal(1_000_000L, evidence!.CommittedCents);
    }

    [Fact]
    public async Task Verified_empty_commitment_list_is_a_real_zero()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, commitmentsVerified: true);

        var evidence = await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Equal(0L, evidence!.CommittedCents);
        Assert.Contains("state=verified", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task Commitment_list_never_confirmed_is_unknown_not_zero()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context, commitmentsVerified: false);

        var evidence = await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Null(evidence!.CommittedCents);
        Assert.Contains("state=unknown", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task Unconfirmed_list_with_rows_is_still_unknown()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context, commitmentsVerified: false);
        await AddCommitmentAsync(context, id, "PO-1", 100);

        Assert.Null((await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None))!.CommittedCents);
    }

    [Fact]
    public async Task Committed_commitment_in_another_currency_makes_the_total_unknown()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", 1_000, currency: "USD");
        await AddCommitmentAsync(context, id, "PO-2", 2_000);

        var evidence = await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None);

        Assert.Null(evidence!.CommittedCents);
    }

    [Fact]
    public async Task Cancelled_commitment_in_another_currency_is_ignored_because_it_counts_for_nothing()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", 1_000, BudgetCommitmentStatus.Cancelled, "USD");
        await AddCommitmentAsync(context, id, "PO-2", 2_000);

        Assert.Equal(2_000L, (await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None))!.CommittedCents);
    }

    [Fact]
    public async Task Counted_commitment_without_a_reference_cannot_be_traced_so_the_total_is_unknown()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "   ", 1_000);

        Assert.Null((await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None))!.CommittedCents);
    }

    [Fact]
    public async Task Total_that_would_overflow_is_unknown_instead_of_wrapping()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", long.MaxValue / 2 + 1);
        await AddCommitmentAsync(context, id, "PO-2", long.MaxValue / 2 + 1);

        Assert.Null((await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None))!.CommittedCents);
    }

    [Fact]
    public async Task Large_amounts_are_exact_integer_cents()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context, allocatedCents: 9_000_000_000_000L);
        await AddCommitmentAsync(context, id, "PO-1", 4_000_000_000_001L);
        await AddCommitmentAsync(context, id, "PO-2", 5_000_000_000_002L);
        var provider = Provider(context);

        Assert.Equal(9_000_000_000_000L, (await provider.GetAllocationAsync("MFG-001", Today, CancellationToken.None))!.AllocatedCents);
        Assert.Equal(9_000_000_000_003L, (await provider.GetCommitmentsAsync("MFG-001", Today, CancellationToken.None))!.CommittedCents);
    }

    [Fact]
    public async Task Over_committed_budget_is_reported_as_it_is_and_never_clamped()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context, allocatedCents: 1_000_000);
        await AddCommitmentAsync(context, id, "PO-1", 1_500_000);
        var provider = Provider(context);

        Assert.Equal(1_000_000L, (await provider.GetAllocationAsync("MFG-001", Today, CancellationToken.None))!.AllocatedCents);
        Assert.Equal(1_500_000L, (await provider.GetCommitmentsAsync("MFG-001", Today, CancellationToken.None))!.CommittedCents);
    }

    [Fact]
    public async Task A_commitment_with_an_unknown_stored_status_is_a_failure_not_a_guess()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", 1_000);
        await context.Database.ExecuteSqlRawAsync("UPDATE BudgetCommitments SET Status = 'Bogus'");

        await using var fresh = _db.CreateContext();
        await Assert.ThrowsAnyAsync<Exception>(() => Provider(fresh).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None));
    }

    // ---------- evidence quality ----------

    [Fact]
    public async Task Metadata_is_populated_with_source_and_the_retrieval_time()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", 100);
        await AddCommitmentAsync(context, id, "PO-2", 200);
        var provider = Provider(context);

        var allocation = await provider.GetAllocationAsync("MFG-001", Today, CancellationToken.None);
        var commitments = await provider.GetCommitmentsAsync("MFG-001", Today, CancellationToken.None);

        Assert.Equal(Now, allocation!.Metadata!.ObservedAt);
        Assert.Equal(Now, commitments!.Metadata!.ObservedAt);
        Assert.Contains($"BudgetAllocations/{id}", allocation.Metadata.Source);
        Assert.Contains("department=Manufacturing", allocation.Metadata.Source);
        Assert.Contains($"allocation={id}", commitments.Metadata.Source);
        Assert.Contains("PO-1", commitments.Metadata.Source);
        Assert.Contains("PO-2", commitments.Metadata.Source);
        Assert.Contains("counted=2", commitments.Metadata.Source);
    }

    [Fact]
    public async Task Long_reference_lists_are_shortened_in_the_source_text()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        for (var i = 1; i <= 15; i++)
        {
            await AddCommitmentAsync(context, id, $"PO-{i:000}", 10);
        }

        var evidence = await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None);

        Assert.Equal(150L, evidence!.CommittedCents);
        Assert.Contains("+5 more", evidence.Metadata!.Source);
    }

    [Fact]
    public async Task The_provider_is_read_only_and_changes_no_rows()
    {
        await using var context = _db.CreateContext();
        var id = await AddAllocationAsync(context);
        await AddCommitmentAsync(context, id, "PO-1", 100);
        var before = await context.BudgetAllocations.AsNoTracking().Select(a => a.UpdatedAtUtc).SingleAsync();

        await Provider(context).GetAllocationAsync("MFG-001", Today, CancellationToken.None);
        await Provider(context).GetCommitmentsAsync("MFG-001", Today, CancellationToken.None);

        await using var check = _db.CreateContext();
        Assert.Equal(before, await check.BudgetAllocations.AsNoTracking().Select(a => a.UpdatedAtUtc).SingleAsync());
        Assert.Equal(1, await check.BudgetCommitments.CountAsync());
        Assert.Equal(1, await check.BudgetAllocations.CountAsync());
    }

    [Fact]
    public async Task Cancellation_is_respected()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Provider(context).GetAllocationAsync("MFG-001", Today, cts.Token));
    }

    [Fact]
    public async Task Database_failure_is_not_hidden_as_missing_evidence()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context);
        await context.Database.ExecuteSqlRawAsync("DROP TABLE BudgetCommitments");
        await context.Database.ExecuteSqlRawAsync("DROP TABLE BudgetAllocations");

        await using var fresh = _db.CreateContext();
        await Assert.ThrowsAnyAsync<Exception>(() => Provider(fresh).GetAllocationAsync("MFG-001", Today, CancellationToken.None));
    }

    [Fact]
    public async Task Provider_can_join_a_transaction_the_caller_already_started()
    {
        await using var context = _db.CreateContext();
        await AddAllocationAsync(context);
        await using var transaction = await context.Database.BeginTransactionAsync();

        var evidence = await Provider(context).GetAllocationAsync("MFG-001", Today, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.NotNull(context.Database.CurrentTransaction);
    }
}
