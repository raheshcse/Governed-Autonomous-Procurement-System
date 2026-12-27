using Procurement.Governance.Models;
using SuperSemantics.Vsl;
using static Procurement.Governance.Policies.PolicySupport;

namespace Procurement.Governance.Policies;

/// <summary>
/// PRE-02 Supplier-specific stock headroom (a VSL PreNode).
///   Available Stock = Supplier On-Hand Stock - Supplier Reservations
///   Gamma Stock     = Available Stock / Requested Quantity
/// Both inputs must be about the proposed supplier AND the proposed product; stock of different suppliers is never combined. Unknown
/// reservations are not zero. Missing, stale, mismatched, negative, inconsistent or out-of-range evidence, and an invalid requested quantity,
/// fail closed as insufficient evidence. The accept/deny decision is the VSL <see cref="GammaEstimate.Sufficient"/> rule: GammaHat must be
/// strictly greater than max(threshold, 1 + delta).
/// </summary>
public sealed class StockHeadroomPolicy
{
    private readonly GovernancePolicyOptions _options;

    /// <summary>Creates the policy. The options are validated.</summary>
    public StockHeadroomPolicy(GovernancePolicyOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        options.ThrowIfInvalid();
        _options = options;
    }

    /// <summary>Evaluates the candidate. Deterministic; does no I/O.</summary>
    public PolicyResult Evaluate(GovernanceCandidate candidate)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        var p = candidate.Proposal;
        var bundle = candidate.Evidence;
        var required = new GammaEstimate(0.0, _options.StockDelta).RequiredGammaHat(_options.StockGammaThreshold);

        var findings = EvidenceChecks.Stock(p, bundle.StockOnHand, bundle.StockReservations, _options, candidate.EvaluatedAt);
        if (p.Quantity is not { } quantity || quantity < 1)
        {
            findings.Add(F("stock.quantity_invalid", "The requested quantity must be a whole number of at least 1."));
        }

        var onHand = bundle.StockOnHand.Value;
        var reservations = bundle.StockReservations.Value;
        var facts = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["runId"] = Text(p.RunId),
            ["supplierId"] = L(p.SupplierId),
            ["productId"] = L(p.ProductId),
            ["requestedQuantity"] = p.Quantity is { } rq ? L(rq) : "(missing)",
            ["onHandQuantity"] = onHand?.OnHandQuantity is { } oh ? L(oh) : "(missing)",
            ["reservedQuantity"] = reservations?.ReservedQuantity is { } rs ? L(rs) : "(missing)",
            ["thresholdConfigured"] = D(_options.StockGammaThreshold),
            ["delta"] = D(_options.StockDelta),
            ["requiredGammaHat"] = D(required),
        };

        if (findings.Count > 0
            || onHand?.OnHandQuantity is not { } onHandQuantity
            || reservations?.ReservedQuantity is not { } reservedQuantity
            || p.Quantity is not { } requested)
        {
            return PolicyResult.Insufficient(GovernancePolicyNames.StockHeadroom, findings, facts);
        }

        long available;
        try
        {
            available = checked(onHandQuantity - reservedQuantity);
        }
        catch (OverflowException)
        {
            return PolicyResult.Insufficient(
                GovernancePolicyNames.StockHeadroom,
                new List<PolicyFinding> { F("stock.arithmetic_overflow", "The available stock could not be calculated without overflow.") },
                facts);
        }

        facts["availableStock"] = L(available);

        var gamma = GammaCalculator.Ratio(available, requested);
        if (gamma is not { } gammaHat)
        {
            return PolicyResult.Insufficient(
                GovernancePolicyNames.StockHeadroom,
                new List<PolicyFinding> { F("stock.gamma_not_computable", "The stock Gamma could not be calculated from the evidence.") },
                facts);
        }

        facts["gammaHat"] = D(gammaHat);
        var estimate = new GammaEstimate(gammaHat, _options.StockDelta);
        if (estimate.Sufficient(_options.StockGammaThreshold))
        {
            return PolicyResult.Allow(GovernancePolicyNames.StockHeadroom, facts, gammaHat, required);
        }

        return PolicyResult.Deny(
            GovernancePolicyNames.StockHeadroom,
            new List<PolicyFinding>
            {
                F("stock.insufficient_headroom", $"Stock headroom {D(gammaHat)} (available {L(available)} / requested {L(requested)}) must be greater than {D(required)}."),
            },
            facts,
            gammaHat,
            required);
    }
}
