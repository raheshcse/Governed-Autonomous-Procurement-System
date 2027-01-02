using System.Text;
using System.Text.Json;
using AuditLedger.Format;
using Procurement.Api.Agent;
using Procurement.Core.Domain.Entities;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Orders;

/// <summary>
/// Keeps what the agent recommended to one person, so that only that person can submit it, and only as it was. Saving it creates no order and approves nothing.
/// </summary>
public sealed class RecommendationStore(ProcurementDbContext db, TimeProvider time)
{
    /// <summary>
    /// Adds a ready proposal to the current unit of work and returns it, or null when the run has nothing that could be ordered. The caller saves it, together with the evidence.
    /// </summary>
    public Recommendation? Add(string userId, ProcurementRunResponse run, string? costCentreCode)
    {
        ArgumentNullException.ThrowIfNull(run);
        if (run.Proposal?.Recommended is not { } offer || run.RunId is not { Length: > 0 and <= 64 })
        {
            return null;
        }

        var proposal = new Procurement.Governance.Models.GovernanceProposal(
            run.RunId, run.ConversationId, run.OriginalRequest, run.NormalizedRequest?.ItemDescription, run.IndustryCode, offer.CategoryName,
            string.IsNullOrWhiteSpace(costCentreCode) ? null : costCentreCode.Trim().ToUpperInvariant(), offer.ProductId, offer.Sku, offer.ProductName,
            offer.SupplierId, offer.SupplierName, offer.UnitOfMeasure, offer.RequestedQuantity, offer.UnitPriceCents, offer.Currency, offer.TotalCents);
        var json = JsonSerializer.Serialize(proposal);
        var recommendation = new Recommendation
        {
            Id = run.RunId,
            RequesterUserId = userId,
            CreatedAtUtc = time.GetUtcNow().UtcDateTime,
            AgentId = SystemIdentities.ProcurementAgent,
            ProposalJson = json,
            ProposalHash = Hashing.Sha256Hex(Encoding.UTF8.GetBytes(json)),
            GovernanceJson = run.Governance is null ? null : JsonSerializer.Serialize(run.Governance),
            Deadline = run.NormalizedRequest?.Deadline,
        };
        db.Recommendations.Add(recommendation);
        return recommendation;
    }
}
