using Procurement.Api.Agent;
using Procurement.Core.Domain.Entities;
using Procurement.Core.Domain.Enums;

namespace Procurement.Api.Presentation;

/// <summary>The cost centre that a recommendation was checked for.</summary>
public sealed record CostCentreView(string Code, string? Department, bool ChosenAutomatically);

/// <summary>
/// What a requester gets of an agent run. It is a list of what may go out, so a field that is added to the recorded run is not sent by accident. The recorded run itself, with the
/// full governance result, stays on the server as it was.
/// </summary>
public sealed record RequesterRunView(
    string RunId,
    string ConversationId,
    RunStatus Status,
    string Message,
    string OriginalRequest,
    string IndustryCode,
    string IndustryName,
    NormalizedRequest? NormalizedRequest,
    IReadOnlyList<MissingInformation> MissingInformation,
    ProcurementPlan? Plan,
    ProcurementProposal? Proposal,
    IReadOnlyList<ProposalOffer> RejectedCandidates,
    IReadOnlyList<string> Assumptions,
    IReadOnlyList<string> Warnings,
    bool PurchaseOrderCreated,
    string Notice,
    ProcurementOutcome? Outcome,
    string? RecommendationId,
    CostCentreView? CostCentre,
    SubmittedOrderReference? SubmittedOrder)
{
    /// <param name="stillOffered">False when the recommended product, its price or its supplier is different now.</param>
    public static RequesterRunView From(ProcurementRunResponse run, bool stillOffered)
    {
        ArgumentNullException.ThrowIfNull(run);
        // After the submission the order says how things stand. The result from before it would only contradict that.
        var outcome = run.SubmittedOrder is not null ? null : OutcomeOf(run, stillOffered);
        if (outcome is { CanSubmit: true } && run.RecommendationId is null)
        {
            outcome = outcome with { State = OutcomeStates.NotVerified, Title = "This recommendation could not be saved.", Message = "It cannot be submitted. Ask the assistant again.", CanSubmit = false };
        }

        return new RequesterRunView(
            run.RunId, run.ConversationId, run.Status, MessageOf(run, outcome), run.OriginalRequest, run.IndustryCode, run.IndustryName, run.NormalizedRequest, run.MissingInformation,
            run.Plan, run.Proposal, run.RejectedCandidates, run.Assumptions, run.Warnings.Where(w => w != RunNotices.NotCleared).ToList(), run.PurchaseOrderCreated, run.Notice, outcome,
            run.RecommendationId,
            run.OrganisationalBudget is { CostCentreCode: { } code } budget ? new CostCentreView(code, budget.Department, budget.CostCentreResolvedAutomatically) : null,
            run.SubmittedOrder);
    }

    /// <summary>The outcome of a recorded run, for the page and for the facts that a follow-up question is answered from.</summary>
    public static ProcurementOutcome? OutcomeOf(ProcurementRunResponse run, bool stillOffered) =>
        run.Proposal is not null ? BusinessWords.Of(run.Governance?.Evaluated ?? false, run.Governance?.Cleared ?? false, Conditions(run), Purchase(run), stillOffered)
        : run.Status == RunStatus.NoEligibleCandidates ? BusinessWords.OfRejected(run.RejectedCandidates)
        : null;

    public static IReadOnlyList<RecordedCondition> Conditions(ProcurementRunResponse run) =>
        run.Governance?.Conditions.Select(c => new RecordedCondition(c.Code, c.Passed, c.Outcome, c.Findings)).ToList() ?? [];

    public static PurchaseFacts Purchase(ProcurementRunResponse run)
    {
        var offer = run.Proposal!.Recommended;
        return new PurchaseFacts(offer.ProductName, offer.SupplierName, offer.RequestedQuantity, offer.TotalCents, offer.Currency, run.OrganisationalBudget?.CostCentreCode);
    }

    /// <summary>Whether the catalogue still has the product at this price from this supplier, and the supplier may still be used.</summary>
    public static bool StillOffered(Product? product, long unitPriceCents, int supplierId) =>
        SameInCatalogue(product, unitPriceCents, supplierId) && product!.Supplier.ComplianceStatus == SupplierComplianceStatus.Approved;

    /// <summary>The rule that a submission and an approval are held to: the product is active, at this price, from this supplier. The supplier's status is a matter for governance.</summary>
    public static bool SameInCatalogue(Product? product, long unitPriceCents, int supplierId) =>
        product is { IsActive: true } && product.UnitPriceCents == unitPriceCents && product.SupplierId == supplierId;

    private static string MessageOf(ProcurementRunResponse run, ProcurementOutcome? outcome) => (run.Status, outcome) switch
    {
        (RunStatus.Answered, _) => BusinessWords.WithoutInternalNames(run.Message),
        (RunStatus.ProposalReady, { CanSubmit: false }) when run.Proposal is { Recommended: var offer } => $"I found {offer.ProductName} from {offer.SupplierName}. {outcome.Title}",
        (RunStatus.NoEligibleCandidates, not null) => outcome.Message,
        _ => run.Message,
    };
}
