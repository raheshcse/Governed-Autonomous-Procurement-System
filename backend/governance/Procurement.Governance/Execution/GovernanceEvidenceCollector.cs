using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;

namespace Procurement.Governance.Execution;

/// <summary>
/// Evidence retrieval, kept separate from policy evaluation. It seals the proposal (takes its hash) FIRST, then asks the providers for
/// independent evidence. A provider that is not configured, returns nothing, or fails produces "unavailable" evidence with a reason,
/// never a default value, so every policy fails closed on it. Provider failures are reported by exception TYPE only: exception text can
/// contain secrets and is not copied into evidence. Cancellation is the one exception that is allowed to propagate.
/// </summary>
public sealed class GovernanceEvidenceCollector
{
    private readonly IGovernanceClock _clock;
    private readonly ISupplierEvidenceProvider? _supplierProvider;
    private readonly IProductRelevanceEvaluator? _relevanceEvaluator;
    private readonly IBudgetEvidenceProvider? _budgetProvider;
    private readonly IStockEvidenceProvider? _stockProvider;
    private readonly IProposalUseEvidenceProvider? _useProvider;

    /// <summary>
    /// Creates the collector. Every provider is optional so that a deployment without (for example) budget evidence still evaluates
    /// safely: the missing provider simply yields unavailable evidence and the dependent policy denies.
    /// </summary>
    public GovernanceEvidenceCollector(
        IGovernanceClock clock,
        ISupplierEvidenceProvider? supplierProvider = null,
        IProductRelevanceEvaluator? relevanceEvaluator = null,
        IBudgetEvidenceProvider? budgetProvider = null,
        IStockEvidenceProvider? stockProvider = null,
        IProposalUseEvidenceProvider? useProvider = null)
    {
        ArgumentNullException.ThrowIfNull(clock);
        _clock = clock;
        _supplierProvider = supplierProvider;
        _relevanceEvaluator = relevanceEvaluator;
        _budgetProvider = budgetProvider;
        _stockProvider = stockProvider;
        _useProvider = useProvider;
    }

    /// <summary>Seals the proposal, takes the evaluation time once, and gathers all evidence.</summary>
    public async Task<GovernanceCandidate> PrepareAsync(GovernanceProposal proposal, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        // Seal before anything else. If the text cannot be represented canonically the seal gets no hash, and INV-03 denies (an ordinary denial, not a Terminal State).
        SealedProposal sealedProposal;
        try
        {
            sealedProposal = ProposalHasher.Seal(proposal);
        }
        catch (ArgumentException)
        {
            sealedProposal = new SealedProposal(proposal, null);
        }

        var now = _clock.UtcNow;
        var asOf = DateOnly.FromDateTime(now.UtcDateTime);

        var supplierProblem = proposal.SupplierId <= 0 || proposal.ProductId <= 0 ? "the proposal has no valid supplier and product id" : null;
        var costCentreProblem = string.IsNullOrWhiteSpace(proposal.CostCentreCode) ? "the proposal has no cost centre" : null;
        var relevanceProblem = string.IsNullOrWhiteSpace(proposal.RunId) || string.IsNullOrWhiteSpace(proposal.ItemDescription) || proposal.ProductId <= 0
            ? "the proposal has no run id, request item or product id"
            : null;

        var supplier = await FetchAsync<SupplierEligibilityEvidence>(
            "Supplier evidence", _supplierProvider, supplierProblem,
            () => _supplierProvider!.GetSupplierEvidenceAsync(proposal.SupplierId, proposal.ProductId, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var relevance = await FetchAsync<ProductRelevanceEvidence>(
            "Product relevance evidence", _relevanceEvaluator, relevanceProblem,
            () => _relevanceEvaluator!.EvaluateAsync(new ProductRelevanceQuery(proposal.RunId, proposal.ProductId, proposal.ItemDescription), cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var allocation = await FetchAsync<BudgetAllocationEvidence>(
            "Budget allocation", _budgetProvider, costCentreProblem,
            () => _budgetProvider!.GetAllocationAsync(proposal.CostCentreCode!, asOf, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var commitments = await FetchAsync<BudgetCommitmentEvidence>(
            "Budget commitments", _budgetProvider, costCentreProblem,
            () => _budgetProvider!.GetCommitmentsAsync(proposal.CostCentreCode!, asOf, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var onHand = await FetchAsync<StockOnHandEvidence>(
            "Supplier on-hand stock", _stockProvider, supplierProblem,
            () => _stockProvider!.GetOnHandAsync(proposal.SupplierId, proposal.ProductId, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var reservations = await FetchAsync<StockReservationEvidence>(
            "Supplier stock reservations", _stockProvider, supplierProblem,
            () => _stockProvider!.GetReservationsAsync(proposal.SupplierId, proposal.ProductId, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var use = await FetchAsync<ProposalUseEvidence>(
            "Proposal use", _useProvider, string.IsNullOrWhiteSpace(proposal.RunId) ? "the proposal has no run id" : null,
            () => _useProvider!.GetUseAsync(proposal.RunId!, cancellationToken),
            cancellationToken).ConfigureAwait(false);

        var bundle = new GovernanceEvidenceBundle(supplier, relevance, allocation, commitments, onHand, reservations) { ProposalUse = use };
        return new GovernanceCandidate(sealedProposal, proposal, bundle, now);
    }

    private static async Task<EvidenceResult<T>> FetchAsync<T>(
        string name,
        object? provider,
        string? inputProblem,
        Func<Task<T?>> call,
        CancellationToken cancellationToken)
        where T : class
    {
        if (provider is null)
        {
            return EvidenceResult<T>.Unavailable($"{name}: no provider is configured.");
        }

        if (inputProblem is not null)
        {
            return EvidenceResult<T>.Unavailable($"{name}: {inputProblem}.");
        }

        try
        {
            var value = await call().ConfigureAwait(false);
            return value is null
                ? EvidenceResult<T>.Unavailable($"{name}: the provider returned no evidence.")
                : EvidenceResult<T>.Available(value);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            return EvidenceResult<T>.Unavailable($"{name}: the provider failed ({ex.GetType().Name}).");
        }
    }
}
