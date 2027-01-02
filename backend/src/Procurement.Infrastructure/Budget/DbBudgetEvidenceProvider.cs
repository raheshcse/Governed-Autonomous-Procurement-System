using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Budget;

/// <summary>
/// The database-backed implementation of the Governance-owned <see cref="IBudgetEvidenceProvider"/> (Phase 6.3).
///
/// It is READ-ONLY and only reports facts. It does not decide whether a budget is enough: it returns the allocated and committed
/// amounts and Governance (PRE-01) works out Remaining = Allocated - Committed and the Gamma. Nothing is calculated twice.
///
/// How it fails closed (the interface can only return evidence or null, so "null" means "no reliable evidence"):
///  - No allocation for the cost centre, an inactive or expired one, or MORE THAN ONE active allocation covering the date
///    (ambiguous): both methods return null.
///  - An allocation exists but its commitments cannot be trusted: the allocation evidence is returned, and the commitment evidence is
///    returned with <c>CommittedCents = null</c> ("unknown"). Governance never treats unknown as zero. This happens when the commitment
///    list was never confirmed complete (<see cref="BudgetAllocation.CommitmentsVerifiedAtUtc"/> is null), a counted commitment has a
///    different or missing currency, a negative amount, no reference, an unknown status, or the total overflows.
///  - A verified zero (confirmed list, nothing counted) is returned as <c>CommittedCents = 0</c>. That is different from "unknown".
///  - A database failure is NOT hidden: the exception propagates, and the evidence collector records "provider failed (ExceptionType)".
///    Cancellation propagates too.
///
/// Allocation and commitments are read in ONE database statement inside one transaction, so a single call never combines amounts
/// from different database states. (The two interface methods are separate calls; each is self-consistent, see the README for the
/// remaining limitation.)
///
/// Only <see cref="BudgetCommitmentStatus.Committed"/> reduces the budget. Released and Cancelled commitments do not.
/// </summary>
public sealed class DbBudgetEvidenceProvider : IBudgetEvidenceProvider
{
    /// <summary>How many commitment references are listed in the evidence source text.</summary>
    private const int MaxReferencesInSource = 10;

    private readonly ProcurementDbContext _db;
    private readonly IGovernanceClock _clock;

    private readonly BudgetEvaluationScope? _scope;

    /// <summary>Creates the provider over the existing application database context.</summary>
    public DbBudgetEvidenceProvider(ProcurementDbContext db, IGovernanceClock clock, BudgetEvaluationScope? scope = null)
    {
        ArgumentNullException.ThrowIfNull(db);
        ArgumentNullException.ThrowIfNull(clock);
        _db = db;
        _clock = clock;
        _scope = scope;
    }

    /// <inheritdoc />
    public async Task<BudgetAllocationEvidence?> GetAllocationAsync(string costCentreCode, DateOnly asOf, CancellationToken cancellationToken)
    {
        var snapshot = await ReadAsync(costCentreCode, asOf, cancellationToken).ConfigureAwait(false);
        return snapshot?.Allocation;
    }

    /// <inheritdoc />
    public async Task<BudgetCommitmentEvidence?> GetCommitmentsAsync(string costCentreCode, DateOnly asOf, CancellationToken cancellationToken)
    {
        var snapshot = await ReadAsync(costCentreCode, asOf, cancellationToken).ConfigureAwait(false);
        return snapshot?.Commitments;
    }

    private sealed record Snapshot(BudgetAllocationEvidence Allocation, BudgetCommitmentEvidence Commitments);

    private async Task<Snapshot?> ReadAsync(string costCentreCode, DateOnly asOf, CancellationToken cancellationToken)
    {
        var code = costCentreCode?.Trim();
        if (string.IsNullOrEmpty(code))
        {
            return null;
        }

        // One transaction (unless the caller already has one) and one statement: allocation and commitments come from the same state.
        var ownsTransaction = _db.Database.CurrentTransaction is null;
        var transaction = ownsTransaction
            ? await _db.Database.BeginTransactionAsync(cancellationToken).ConfigureAwait(false)
            : null;
        try
        {
            var matches = await _db.BudgetAllocations
                .AsNoTracking()
                .Include(a => a.Commitments)
                .Where(a => a.CostCentreCode == code && a.IsActive && a.PeriodStart <= asOf && a.PeriodEnd >= asOf)
                .OrderBy(a => a.Id)
                .Take(2)
                .ToListAsync(cancellationToken)
                .ConfigureAwait(false);

            // None (missing, inactive, expired) or more than one (ambiguous): no reliable allocation.
            if (matches.Count != 1)
            {
                return null;
            }

            return Build(matches[0], _clock.UtcNow, _scope?.ExcludedOrderId);
        }
        finally
        {
            if (transaction is not null)
            {
                await transaction.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static Snapshot Build(BudgetAllocation allocation, DateTimeOffset now, int? excludedOrderId)
    {
        var currency = string.IsNullOrWhiteSpace(allocation.Currency) ? null : allocation.Currency;

        var allocationEvidence = new BudgetAllocationEvidence(
            new EvidenceMetadata(
                $"sqlite:BudgetAllocations/{allocation.Id.ToString(CultureInfo.InvariantCulture)};department={allocation.Department};updated={allocation.UpdatedAtUtc:O}",
                now),
            allocation.CostCentreCode,
            allocation.PeriodStart,
            allocation.PeriodEnd,
            allocation.AllocatedCents,
            currency);

        var committed = SumCommitted(allocation, excludedOrderId, out var counted, out var references);
        var listed = references.Take(MaxReferencesInSource).ToList();
        var more = references.Count > listed.Count ? $",+{references.Count - listed.Count} more" : string.Empty;
        var state = committed is null ? "unknown" : "verified";

        var commitmentEvidence = new BudgetCommitmentEvidence(
            new EvidenceMetadata(
                $"sqlite:BudgetCommitments/allocation={allocation.Id.ToString(CultureInfo.InvariantCulture)};state={state};counted={counted.ToString(CultureInfo.InvariantCulture)};refs={string.Join(",", listed)}{more}",
                now),
            allocation.CostCentreCode,
            allocation.PeriodStart,
            allocation.PeriodEnd,
            committed,
            currency);

        return new Snapshot(allocationEvidence, commitmentEvidence);
    }

    /// <summary>
    /// The total of the commitments that reduce the budget, or null if it cannot be established reliably.
    /// Null is "unknown" and is never turned into zero.
    /// </summary>
    private static long? SumCommitted(BudgetAllocation allocation, int? excludedOrderId, out int counted, out List<string> references)
    {
        counted = 0;
        references = new List<string>();

        // The list of commitments was never confirmed complete, so an empty list proves nothing.
        if (allocation.CommitmentsVerifiedAtUtc is null)
        {
            return null;
        }

        if (string.IsNullOrWhiteSpace(allocation.Currency))
        {
            return null;
        }

        long total = 0;
        // When an already approved order is checked again, its own commitment is not counted against it a second time.
        foreach (var commitment in allocation.Commitments.Where(c => excludedOrderId is null || c.OrderId != excludedOrderId).OrderBy(c => c.Id))
        {
            switch (commitment.Status)
            {
                case BudgetCommitmentStatus.Released:
                case BudgetCommitmentStatus.Cancelled:
                    continue;
                case BudgetCommitmentStatus.Committed:
                    break;
                default:
                    return null; // A status this code does not understand cannot be guessed.
            }

            if (commitment.AllocationId != allocation.Id
                || string.IsNullOrWhiteSpace(commitment.Reference)
                || commitment.AmountCents < 0
                || !string.Equals(commitment.Currency, allocation.Currency, StringComparison.Ordinal))
            {
                return null;
            }

            try
            {
                total = checked(total + commitment.AmountCents);
            }
            catch (OverflowException)
            {
                return null;
            }

            counted++;
            references.Add(commitment.Reference);
        }

        return total;
    }
}
