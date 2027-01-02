using Microsoft.EntityFrameworkCore;
using Procurement.Governance.Models;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.Orders;

/// <summary>
/// Set for one request only, by the order workflow, to the order that governance is checking: that order is of course made from the proposal and is not a duplicate of itself.
/// Nothing else can be left out, and no request body reaches this value.
/// </summary>
public sealed class ProposalUseScope
{
    public int? EvaluatedOrderId { get; set; }
}

/// <summary>Reads which orders were made from a saved recommendation. Read only. A database failure is not hidden: the collector then reports the use as unavailable.</summary>
public sealed class DbProposalUseEvidenceProvider(ProcurementDbContext db, IGovernanceClock clock, ProposalUseScope scope) : IProposalUseEvidenceProvider
{
    /// <inheritdoc />
    public async Task<ProposalUseEvidence?> GetUseAsync(string proposalId, CancellationToken cancellationToken)
    {
        var numbers = await db.Orders.AsNoTracking()
            .Where(o => o.RecommendationId == proposalId && o.Id != (scope.EvaluatedOrderId ?? 0))
            .OrderBy(o => o.Id)
            .Select(o => o.OrderNumber)
            .ToListAsync(cancellationToken)
            .ConfigureAwait(false);
        return new ProposalUseEvidence(new EvidenceMetadata("sqlite:Orders/recommendation", clock.UtcNow), proposalId, numbers);
    }
}
