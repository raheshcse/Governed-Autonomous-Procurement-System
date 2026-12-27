using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Seeding;

/// <summary>How many NEW rows a budget seeding run added. All zeros means the data was already there.</summary>
public sealed record BudgetSeedResult(int AllocationsAdded, int CommitmentsAdded)
{
    public int TotalAdded => AllocationsAdded + CommitmentsAdded;
}

/// <summary>
/// Adds the demonstration budget data, safely, any number of times.
///
/// Rules (the same philosophy as <see cref="CatalogueSeeder"/>):
///  - An allocation is looked up by its natural key (cost centre + period start) and inserted ONLY if it is missing.
///  - Commitments are added ONLY together with a newly inserted allocation. If an allocation already exists, its commitments are never
///    touched, so a deleted, edited or added commitment is never put back or changed.
///  - Nothing is ever updated or deleted. A user-modified allocation (amount, active flag, period) is left exactly as it is.
///  - Everything happens in one transaction.
///
/// The demonstration data is database rows, not application logic: the provider has no knowledge of these departments.
/// </summary>
public sealed class BudgetSeeder
{
    private readonly ProcurementDbContext _db;

    public BudgetSeeder(ProcurementDbContext db) => _db = db;

    /// <summary>The demonstration financial year used by the seeded allocations (1 April to 31 March, New Zealand style).</summary>
    public static readonly DateOnly DemoPeriodStart = new(2026, 4, 1);
    public static readonly DateOnly DemoPeriodEnd = new(2027, 3, 31);

    private sealed record SeedCommitment(string Reference, long AmountCents, BudgetCommitmentStatus Status);

    private sealed record SeedAllocation(string Department, string CostCentreCode, long AllocatedCents, IReadOnlyList<SeedCommitment> Commitments);

    /// <summary>
    /// Manufacturing / MFG-001: NZ$100,000.00 allocated, NZ$30,000.00 committed (two committed items; a third, cancelled item is ignored),
    /// so NZ$70,000.00 remains. Maintenance / MNT-001: NZ$50,000.00 allocated with a confirmed empty commitment list (verified zero).
    /// </summary>
    private static readonly IReadOnlyList<SeedAllocation> DemoAllocations = new[]
    {
        new SeedAllocation("Manufacturing", "MFG-001", 10_000_000, new[]
        {
            new SeedCommitment("DEMO-COMMIT-001", 1_800_000, BudgetCommitmentStatus.Committed),
            new SeedCommitment("DEMO-COMMIT-002", 1_200_000, BudgetCommitmentStatus.Committed),
            new SeedCommitment("DEMO-COMMIT-003", 500_000, BudgetCommitmentStatus.Cancelled),
        }),
        new SeedAllocation("Maintenance", "MNT-001", 5_000_000, Array.Empty<SeedCommitment>()),
    };

    public async Task<BudgetSeedResult> SeedAsync(CancellationToken cancellationToken = default)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync(cancellationToken);
        var now = DateTime.UtcNow;
        var allocationsAdded = 0;
        var commitmentsAdded = 0;

        foreach (var seed in DemoAllocations)
        {
            var exists = await _db.BudgetAllocations.AsNoTracking()
                .AnyAsync(a => a.CostCentreCode == seed.CostCentreCode && a.PeriodStart == DemoPeriodStart, cancellationToken);
            if (exists)
            {
                continue;
            }

            var allocation = new BudgetAllocation
            {
                Department = seed.Department,
                CostCentreCode = seed.CostCentreCode,
                AllocatedCents = seed.AllocatedCents,
                Currency = Currency.Code,
                PeriodStart = DemoPeriodStart,
                PeriodEnd = DemoPeriodEnd,
                IsActive = true,
                CommitmentsVerifiedAtUtc = now,
                CreatedAtUtc = now,
                UpdatedAtUtc = now,
            };
            foreach (var commitment in seed.Commitments)
            {
                allocation.Commitments.Add(new BudgetCommitment
                {
                    Reference = commitment.Reference,
                    AmountCents = commitment.AmountCents,
                    Currency = Currency.Code,
                    Status = commitment.Status,
                    CreatedAtUtc = now,
                    UpdatedAtUtc = now,
                });
            }

            _db.BudgetAllocations.Add(allocation);
            allocationsAdded++;
            commitmentsAdded += seed.Commitments.Count;
        }

        await _db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new BudgetSeedResult(allocationsAdded, commitmentsAdded);
    }
}
