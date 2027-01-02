using Procurement.Core.Domain.Enums;

namespace Procurement.Api.Agent;

/// <summary>
/// Deterministic backend validation and arithmetic. The model never calculates a total and never decides eligibility:
/// this class does, from catalogue facts only. Unknown facts become <see cref="ValidationStatus.Unknown"/>, never a pass.
/// </summary>
public static class ProposalValidator
{
    public const string CatalogueCurrency = "NZD";

    /// <summary>
    /// The production path. A product must first be the item that was asked for (relevance), then pass the commercial checks.
    /// A failed relevance check makes <see cref="ProposalOffer.PassedValidation"/> false, so the product can never be recommended.
    /// </summary>
    public static ProposalOffer Evaluate(ProductSummary product, NormalizedRequest request, string productDescription)
    {
        var relevance = ProductRelevance.Evaluate(request.ItemDescription, product.Name, productDescription, product.Category);
        var offer = Evaluate(product, request);
        var check = new ValidationCheck("relevance", relevance.IsRelevant ? ValidationStatus.Passed : ValidationStatus.Failed, relevance.Message);
        var checks = new List<ValidationCheck> { check };
        checks.AddRange(offer.Checks);
        return offer with { Checks = checks, PassedValidation = offer.PassedValidation && relevance.IsRelevant };
    }

    /// <summary>Commercial checks only (supplier, active, quantity, stock, budget, delivery). Does not know what was asked for; production code uses the overload with relevance.</summary>
    public static ProposalOffer Evaluate(ProductSummary product, NormalizedRequest request)
    {
        var status = Enum.TryParse<SupplierComplianceStatus>(product.SupplierStatus, out var parsed) ? parsed : SupplierComplianceStatus.Blocked;
        var qty = request.Quantity;

        long? total = null;
        var checks = new List<ValidationCheck>();

        // Eligibility: only Approved suppliers pass. Pending, Suspended and Blocked never do.
        checks.Add(status == SupplierComplianceStatus.Approved
            ? new ValidationCheck("supplier_eligible", ValidationStatus.Passed, $"{product.Supplier} is an approved supplier.")
            : new ValidationCheck("supplier_eligible", ValidationStatus.Failed, $"{product.Supplier} is {status} and cannot be selected."));

        checks.Add(product.IsActive
            ? new ValidationCheck("product_active", ValidationStatus.Passed, "The product is active in the catalogue.")
            : new ValidationCheck("product_active", ValidationStatus.Failed, "The product is not active."));

        if (qty is null or < 1)
        {
            checks.Add(new ValidationCheck("quantity_valid", ValidationStatus.Failed, "No valid quantity was given."));
        }
        else
        {
            try
            {
                total = checked(product.UnitPriceCents * qty.Value);
                checks.Add(new ValidationCheck("quantity_valid", ValidationStatus.Passed, $"Quantity {qty} is valid."));
            }
            catch (OverflowException)
            {
                checks.Add(new ValidationCheck("quantity_valid", ValidationStatus.Failed, "The total is too large to calculate."));
            }
        }

        if (!product.TracksStock || product.StockQuantity is null)
        {
            checks.Add(new ValidationCheck("stock", ValidationStatus.Unknown, "Stock is not tracked for this product, so availability is unknown."));
        }
        else if (qty is { } q && product.StockQuantity >= q)
        {
            checks.Add(new ValidationCheck("stock", ValidationStatus.Passed, $"{product.StockQuantity} in stock covers the {q} requested."));
        }
        else
        {
            checks.Add(new ValidationCheck("stock", ValidationStatus.Failed, $"Only {product.StockQuantity} in stock."));
        }

        if (request.BudgetCents is null)
        {
            checks.Add(new ValidationCheck("budget", ValidationStatus.NotApplicable, "You gave no spending limit of your own."));
        }
        else if (!string.Equals(request.Currency, product.Currency, StringComparison.OrdinalIgnoreCase))
        {
            checks.Add(new ValidationCheck("budget", ValidationStatus.Unknown, $"The budget is in {request.Currency} but the catalogue price is in {product.Currency}; no conversion is done."));
        }
        else if (total is null)
        {
            checks.Add(new ValidationCheck("budget", ValidationStatus.Unknown, "The total could not be calculated."));
        }
        else if (total <= request.BudgetCents)
        {
            checks.Add(new ValidationCheck("budget", ValidationStatus.Passed, "The subtotal is within the spending limit you gave."));
        }
        else
        {
            checks.Add(new ValidationCheck("budget", ValidationStatus.Failed, "The subtotal is over the spending limit you gave."));
        }

        if (!string.IsNullOrWhiteSpace(request.Deadline))
        {
            checks.Add(new ValidationCheck("delivery_time", ValidationStatus.Unknown, "The catalogue has no delivery times, so the deadline cannot be checked."));
        }

        return new ProposalOffer(
            product.Id, product.Sku, product.Name, product.Category, product.SupplierId, product.Supplier, status,
            product.UnitOfMeasure, product.UnitPriceCents, product.Currency, product.TracksStock, product.StockQuantity,
            qty, total, total, checks.All(c => c.Status != ValidationStatus.Failed), checks);
    }
}

/// <summary>Builds the final proposal from backend-validated offers. Explanation text from the model is cleaned, never trusted for numbers.</summary>
public static class ProposalBuilder
{
    public static ProcurementProposal? Build(IReadOnlyList<ProposalOffer> orderedOffers, string? modelRationale)
    {
        var passing = orderedOffers.Where(o => o.PassedValidation).ToList();
        if (passing.Count == 0)
        {
            return null;
        }

        var recommended = passing[0];
        var unknowns = new List<string>
        {
            "Delivery times, shipping costs, taxes and supplier quality scores are not in the catalogue and are unknown.",
        };
        unknowns.AddRange(recommended.Checks.Where(c => c.Status == ValidationStatus.Unknown).Select(c => c.Message));

        var explanation = TextSanitizer.Clean(modelRationale, 800)
            ?? $"{recommended.ProductName} from {recommended.SupplierName} is the best match that passed validation.";

        return new ProcurementProposal(recommended, passing.Skip(1).Take(2).ToList(), explanation, unknowns.Distinct().ToList());
    }
}
