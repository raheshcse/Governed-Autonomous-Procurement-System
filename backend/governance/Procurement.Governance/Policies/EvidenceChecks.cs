using Procurement.Core.Domain;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using static Procurement.Governance.Policies.PolicySupport;

namespace Procurement.Governance.Policies;

/// <summary>
/// The deterministic checks on proposals and evidence. They return findings (an empty list means "nothing wrong") and never throw
/// for bad data. INV-04 runs all of them; each policy re-runs the ones it depends on, so no policy can be satisfied by evidence
/// that INV-04 would reject, even if the policies are used on their own.
/// </summary>
internal static class EvidenceChecks
{
    /// <summary>Source present, observation time present, not from the future (beyond the skew tolerance), not older than the maximum age.</summary>
    public static List<PolicyFinding> Metadata(string name, EvidenceMetadata? metadata, TimeSpan maxAge, GovernancePolicyOptions options, DateTimeOffset now)
    {
        var findings = new List<PolicyFinding>();
        if (metadata is null)
        {
            findings.Add(F($"{name}.metadata_missing", $"The {name} evidence has no metadata (source and observation time)."));
            return findings;
        }

        if (string.IsNullOrWhiteSpace(metadata.Source))
        {
            findings.Add(F($"{name}.source_missing", $"The {name} evidence does not say where it came from."));
        }

        if (metadata.ObservedAt is not { } observed)
        {
            findings.Add(F($"{name}.timestamp_missing", $"The {name} evidence has no observation time, so its freshness cannot be judged."));
            return findings;
        }

        if (observed - now > options.ClockSkewTolerance)
        {
            findings.Add(F($"{name}.timestamp_future", $"The {name} evidence claims to have been observed in the future ({observed:O})."));
        }
        else if (now - observed > maxAge)
        {
            findings.Add(F($"{name}.stale", $"The {name} evidence was observed at {observed:O}, which is older than the allowed {maxAge}."));
        }

        return findings;
    }

    /// <summary>The proposal itself: required identifiers, positive quantity, non-negative money, NZD, and total = unit price x quantity.</summary>
    public static List<PolicyFinding> Proposal(GovernanceProposal p)
    {
        var findings = new List<PolicyFinding>();
        Require(findings, "proposal.run_id_missing", "The run id is missing.", p.RunId);
        Require(findings, "proposal.industry_missing", "The industry is missing.", p.IndustryCode);
        Require(findings, "proposal.item_description_missing", "The validated request item is missing.", p.ItemDescription);
        Require(findings, "proposal.cost_centre_missing", "The cost centre is missing.", p.CostCentreCode);

        if (p.ProductId <= 0)
        {
            findings.Add(F("proposal.product_id_invalid", "The product id must be positive."));
        }

        if (p.SupplierId <= 0)
        {
            findings.Add(F("proposal.supplier_id_invalid", "The supplier id must be positive."));
        }

        if (p.Quantity is not { } quantity || quantity < 1)
        {
            findings.Add(F("proposal.quantity_invalid", "The quantity must be a whole number of at least 1."));
        }

        if (!string.Equals(p.Currency, Currency.Code, StringComparison.Ordinal))
        {
            findings.Add(F("proposal.currency_invalid", $"The currency must be {Currency.Code} (was {Text(p.Currency)})."));
        }

        if (p.UnitPriceCents < 0)
        {
            findings.Add(F("proposal.unit_price_negative", "The unit price must not be negative."));
        }
        else if (p.UnitPriceCents > GammaCalculator.MaxSafeInteger)
        {
            findings.Add(F("proposal.unit_price_out_of_range", "The unit price is too large to be handled exactly."));
        }

        if (p.TotalCents is not { } total)
        {
            findings.Add(F("proposal.total_missing", "The total procurement amount is missing."));
        }
        else if (total < 0)
        {
            findings.Add(F("proposal.total_negative", "The total procurement amount must not be negative."));
        }
        else if (total > GammaCalculator.MaxSafeInteger)
        {
            findings.Add(F("proposal.total_out_of_range", "The total procurement amount is too large to be handled exactly."));
        }

        if (p.Quantity is { } q && q >= 1 && p.UnitPriceCents >= 0 && p.TotalCents is { } t && t >= 0)
        {
            try
            {
                var expected = checked(p.UnitPriceCents * q);
                if (expected != t)
                {
                    findings.Add(F("proposal.total_inconsistent", $"The total {L(t)} does not equal the unit price {L(p.UnitPriceCents)} times the quantity {q}."));
                }
            }
            catch (OverflowException)
            {
                findings.Add(F("proposal.total_overflow", "The unit price times the quantity is too large to calculate."));
            }
        }

        return findings;
    }

    /// <summary>Supplier evidence: obtained, valid metadata, about this supplier and product, product belongs to the supplier, status is a known value.</summary>
    public static List<PolicyFinding> Supplier(GovernanceProposal p, EvidenceResult<SupplierEligibilityEvidence> result, GovernancePolicyOptions options, DateTimeOffset now)
    {
        var findings = new List<PolicyFinding>();
        if (result.Value is not { } e)
        {
            findings.Add(F("supplier.evidence_unavailable", $"Supplier evidence is unavailable: {result.UnavailableReason ?? "no reason given"}."));
            return findings;
        }

        findings.AddRange(Metadata("supplier", e.Metadata, options.SupplierEvidenceMaxAge, options, now));
        if (e.SupplierId != p.SupplierId)
        {
            findings.Add(F("supplier.supplier_mismatch", $"The supplier evidence is for supplier {e.SupplierId}, not the proposed supplier {p.SupplierId}."));
        }

        if (e.ProductId != p.ProductId)
        {
            findings.Add(F("supplier.product_mismatch", $"The supplier evidence is for product {e.ProductId}, not the proposed product {p.ProductId}."));
        }

        if (e.ProductSupplierId != p.SupplierId)
        {
            findings.Add(F("supplier.product_supplier_mismatch", $"Product {p.ProductId} is supplied by supplier {e.ProductSupplierId}, not the proposed supplier {p.SupplierId}."));
        }

        if (!Enum.IsDefined(e.ComplianceStatus))
        {
            findings.Add(F("supplier.status_invalid", $"The supplier compliance status ({(int)e.ComplianceStatus}) is not a known value."));
        }

        return findings;
    }

    /// <summary>Relevance evidence: obtained, valid metadata, and correlated with this run, product and original request item.</summary>
    public static List<PolicyFinding> Relevance(GovernanceProposal p, EvidenceResult<ProductRelevanceEvidence> result, GovernancePolicyOptions options, DateTimeOffset now)
    {
        var findings = new List<PolicyFinding>();
        if (result.Value is not { } e)
        {
            findings.Add(F("relevance.evidence_unavailable", $"Product relevance evidence is unavailable: {result.UnavailableReason ?? "no reason given"}."));
            return findings;
        }

        findings.AddRange(Metadata("relevance", e.Metadata, options.RelevanceEvidenceMaxAge, options, now));
        if (!string.Equals(e.RunId, p.RunId, StringComparison.Ordinal))
        {
            findings.Add(F("relevance.run_mismatch", "The relevance evidence belongs to a different run than the proposal."));
        }

        if (e.ProductId != p.ProductId)
        {
            findings.Add(F("relevance.product_mismatch", $"The relevance evidence is for product {e.ProductId}, not the proposed product {p.ProductId}."));
        }

        if (!string.Equals(e.ItemDescription, p.ItemDescription, StringComparison.Ordinal))
        {
            findings.Add(F("relevance.request_mismatch", "The relevance evidence was produced for a different request item than the original validated request."));
        }

        return findings;
    }

    /// <summary>Budget evidence: allocation and commitments obtained, fresh, for this cost centre and the same current period, NZD, amounts known and in range.</summary>
    public static List<PolicyFinding> Budget(
        GovernanceProposal p,
        EvidenceResult<BudgetAllocationEvidence> allocation,
        EvidenceResult<BudgetCommitmentEvidence> commitments,
        GovernancePolicyOptions options,
        DateTimeOffset now)
    {
        var findings = new List<PolicyFinding>();
        var today = DateOnly.FromDateTime(now.UtcDateTime);

        if (allocation.Value is not { } a)
        {
            findings.Add(F("budget.allocation_unavailable", $"The budget allocation is unavailable: {allocation.UnavailableReason ?? "no reason given"}."));
        }
        else
        {
            findings.AddRange(Metadata("budget_allocation", a.Metadata, options.BudgetAllocationMaxAge, options, now));
            BudgetScope(findings, "allocation", p, a.CostCentreCode, a.Currency, a.PeriodStart, a.PeriodEnd, today);
            AmountKnown(findings, "budget.allocation", "allocation", a.AllocatedCents);
        }

        if (commitments.Value is not { } c)
        {
            findings.Add(F("budget.commitments_unavailable", $"The existing budget commitments are unavailable and are not assumed to be zero: {commitments.UnavailableReason ?? "no reason given"}."));
        }
        else
        {
            findings.AddRange(Metadata("budget_commitments", c.Metadata, options.BudgetCommitmentMaxAge, options, now));
            BudgetScope(findings, "commitments", p, c.CostCentreCode, c.Currency, c.PeriodStart, c.PeriodEnd, today);
            AmountKnown(findings, "budget.commitments", "commitments", c.CommittedCents);
        }

        if (allocation.Value is { } a2 && commitments.Value is { } c2 && (a2.PeriodStart != c2.PeriodStart || a2.PeriodEnd != c2.PeriodEnd))
        {
            findings.Add(F("budget.period_mismatch", "The allocation and the commitments are for different budget periods."));
        }

        return findings;
    }

    /// <summary>Stock evidence: both items obtained, fresh, specific to this supplier and product, quantities known, non-negative, in range and consistent.</summary>
    public static List<PolicyFinding> Stock(
        GovernanceProposal p,
        EvidenceResult<StockOnHandEvidence> onHand,
        EvidenceResult<StockReservationEvidence> reservations,
        GovernancePolicyOptions options,
        DateTimeOffset now)
    {
        var findings = new List<PolicyFinding>();
        long? onHandValue = null;
        long? reservedValue = null;

        // Quantities are only comparable when counted in the same unit. No conversion rule exists, so none is guessed.
        var proposalUnit = p.UnitOfMeasure?.Trim();
        if (string.IsNullOrEmpty(proposalUnit))
        {
            findings.Add(F("stock.proposal_unit_missing", "The proposal has no unit of measure, so its quantity cannot be compared with stock."));
        }

        if (onHand.Value is not { } o)
        {
            findings.Add(F("stock.on_hand_unavailable", $"Supplier on-hand stock is unavailable: {onHand.UnavailableReason ?? "no reason given"}."));
        }
        else
        {
            findings.AddRange(Metadata("stock_on_hand", o.Metadata, options.StockEvidenceMaxAge, options, now));
            if (o.SupplierId != p.SupplierId)
            {
                findings.Add(F("stock.supplier_mismatch", $"The stock evidence is for supplier {o.SupplierId}, not the proposed supplier {p.SupplierId}."));
            }

            if (o.ProductId != p.ProductId)
            {
                findings.Add(F("stock.product_mismatch", $"The stock evidence is for product {o.ProductId}, not the proposed product {p.ProductId}."));
            }

            StockUnit(findings, proposalUnit, o.UnitOfMeasure, "stock.unit_missing", "stock.unit_mismatch", "on-hand stock");

            if (!o.TracksStock)
            {
                findings.Add(F("stock.not_tracked", "This product has no tracked stock level, so availability is unknown."));
            }
            else if (o.OnHandQuantity is not { } value)
            {
                findings.Add(F("stock.on_hand_missing", "The supplier on-hand quantity is unknown."));
            }
            else if (value < 0)
            {
                findings.Add(F("stock.on_hand_negative", "The supplier on-hand quantity must not be negative."));
            }
            else if (value > GammaCalculator.MaxSafeInteger)
            {
                findings.Add(F("stock.on_hand_out_of_range", "The supplier on-hand quantity is too large to be handled exactly."));
            }
            else
            {
                onHandValue = value;
            }
        }

        if (reservations.Value is not { } r)
        {
            findings.Add(F("stock.reservations_unavailable", $"Supplier reservations are unavailable and are not assumed to be zero: {reservations.UnavailableReason ?? "no reason given"}."));
        }
        else
        {
            findings.AddRange(Metadata("stock_reservations", r.Metadata, options.StockEvidenceMaxAge, options, now));
            if (r.SupplierId != p.SupplierId)
            {
                findings.Add(F("stock.reservation_supplier_mismatch", $"The reservation evidence is for supplier {r.SupplierId}, not the proposed supplier {p.SupplierId}."));
            }

            if (r.ProductId != p.ProductId)
            {
                findings.Add(F("stock.reservation_product_mismatch", $"The reservation evidence is for product {r.ProductId}, not the proposed product {p.ProductId}."));
            }

            StockUnit(findings, proposalUnit, r.UnitOfMeasure, "stock.reservation_unit_missing", "stock.reservation_unit_mismatch", "reserved stock");

            if (r.ReservedQuantity is not { } value)
            {
                findings.Add(F("stock.reservations_missing", "The reserved quantity is unknown and is not assumed to be zero."));
            }
            else if (value < 0)
            {
                findings.Add(F("stock.reservation_negative", "The reserved quantity must not be negative."));
            }
            else if (value > GammaCalculator.MaxSafeInteger)
            {
                findings.Add(F("stock.reservation_out_of_range", "The reserved quantity is too large to be handled exactly."));
            }
            else
            {
                reservedValue = value;
            }
        }

        if (onHandValue is { } have && reservedValue is { } held && held > have)
        {
            findings.Add(F("stock.reservation_exceeds_on_hand", $"Reservations ({L(held)}) exceed on-hand stock ({L(have)}), so the evidence is inconsistent."));
        }

        return findings;
    }

    private static void StockUnit(List<PolicyFinding> findings, string? proposalUnit, string? evidenceUnit, string missingCode, string mismatchCode, string what)
    {
        var unit = evidenceUnit?.Trim();
        if (string.IsNullOrEmpty(unit))
        {
            findings.Add(F(missingCode, $"The unit of measure of the {what} is unknown, so it cannot be compared with the requested quantity."));
        }
        else if (!string.IsNullOrEmpty(proposalUnit) && !string.Equals(unit, proposalUnit, StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(F(mismatchCode, $"The {what} is counted in '{unit}' but the proposal quantity is in '{proposalUnit}'. No conversion rule exists, so the quantities are not compared."));
        }
    }

    private static void Require(List<PolicyFinding> findings, string code, string message, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            findings.Add(F(code, message));
        }
    }

    private static void BudgetScope(
        List<PolicyFinding> findings,
        string kind,
        GovernanceProposal p,
        string? costCentre,
        string? currency,
        DateOnly start,
        DateOnly end,
        DateOnly today)
    {
        if (string.IsNullOrWhiteSpace(p.CostCentreCode)
            || string.IsNullOrWhiteSpace(costCentre)
            || !string.Equals(costCentre.Trim(), p.CostCentreCode.Trim(), StringComparison.OrdinalIgnoreCase))
        {
            findings.Add(F($"budget.{kind}_cost_centre_mismatch", $"The budget {kind} is not for the proposal's cost centre ({Text(p.CostCentreCode)})."));
        }

        if (!string.Equals(currency, Currency.Code, StringComparison.Ordinal))
        {
            findings.Add(F($"budget.{kind}_currency_mismatch", $"The budget {kind} currency must be {Currency.Code} (was {Text(currency)}); no conversion is done."));
        }

        if (end < start)
        {
            findings.Add(F($"budget.{kind}_period_invalid", $"The budget {kind} period ends before it starts."));
        }
        else if (today < start || today > end)
        {
            findings.Add(F($"budget.{kind}_period_not_current", $"The budget {kind} period {start:yyyy-MM-dd} to {end:yyyy-MM-dd} does not include today ({today:yyyy-MM-dd})."));
        }
    }

    private static void AmountKnown(List<PolicyFinding> findings, string codePrefix, string label, long? amount)
    {
        if (amount is not { } value)
        {
            findings.Add(F($"{codePrefix}_unknown", $"The budget {label} amount is unknown."));
        }
        else if (value < 0)
        {
            findings.Add(F($"{codePrefix}_negative", $"The budget {label} amount must not be negative."));
        }
        else if (value > GammaCalculator.MaxSafeInteger)
        {
            findings.Add(F($"{codePrefix}_out_of_range", $"The budget {label} amount is too large to be handled exactly."));
        }
    }
}
