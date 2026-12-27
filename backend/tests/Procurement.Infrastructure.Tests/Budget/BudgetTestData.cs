using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Budget;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Tests.Budget;

/// <summary>Helpers for the budget tests: a fixed clock and direct row creation (the provider never writes, so tests write rows themselves).</summary>
internal static class BudgetTestData
{
    public static readonly DateTimeOffset Now = new(2026, 6, 15, 2, 0, 0, TimeSpan.Zero);

    public static readonly DateOnly Today = new(2026, 6, 15);

    public static readonly DateOnly PeriodStart = new(2026, 4, 1);

    public static readonly DateOnly PeriodEnd = new(2027, 3, 31);

    public sealed class FixedClock : IGovernanceClock
    {
        public FixedClock(DateTimeOffset now) => UtcNow = now;

        public DateTimeOffset UtcNow { get; }
    }

    public static DbBudgetEvidenceProvider Provider(ProcurementDbContext context, DateTimeOffset? now = null) =>
        new(context, new FixedClock(now ?? Now));

    public static async Task<int> AddAllocationAsync(
        ProcurementDbContext context,
        string costCentre = "MFG-001",
        string department = "Manufacturing",
        long allocatedCents = 10_000_000,
        string currency = "NZD",
        DateOnly? start = null,
        DateOnly? end = null,
        bool isActive = true,
        bool commitmentsVerified = true)
    {
        var allocation = new BudgetAllocation
        {
            Department = department,
            CostCentreCode = costCentre,
            AllocatedCents = allocatedCents,
            Currency = currency,
            PeriodStart = start ?? PeriodStart,
            PeriodEnd = end ?? PeriodEnd,
            IsActive = isActive,
            CommitmentsVerifiedAtUtc = commitmentsVerified ? Now.UtcDateTime : null,
        };
        context.BudgetAllocations.Add(allocation);
        await context.SaveChangesAsync();
        return allocation.Id;
    }

    public static async Task AddCommitmentAsync(
        ProcurementDbContext context,
        int allocationId,
        string reference,
        long amountCents,
        BudgetCommitmentStatus status = BudgetCommitmentStatus.Committed,
        string currency = "NZD")
    {
        context.BudgetCommitments.Add(new BudgetCommitment
        {
            AllocationId = allocationId,
            Reference = reference,
            AmountCents = amountCents,
            Currency = currency,
            Status = status,
        });
        await context.SaveChangesAsync();
    }

    /// <summary>A proposal for the given cost centre and total, with every other field valid. Only budget evidence is used by PRE-01.</summary>
    public static GovernanceProposal Proposal(string costCentre, long totalCents) => new(
        RunId: "run-1",
        ConversationId: "conv-1",
        OriginalRequest: "I need safety helmets",
        ItemDescription: "safety helmets",
        IndustryCode: "construction",
        CategoryName: "Safety & PPE",
        CostCentreCode: costCentre,
        ProductId: 1,
        Sku: "HELM-01",
        ProductName: "Safety Helmet Yellow",
        SupplierId: 1,
        SupplierName: "Northwind Safety Supplies",
        UnitOfMeasure: "each",
        Quantity: 1,
        UnitPriceCents: totalCents,
        Currency: "NZD",
        TotalCents: totalCents);
}
