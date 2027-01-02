using System.Globalization;
using System.Text.RegularExpressions;
using Procurement.Api.Agent;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;

namespace Procurement.Api.Presentation;

/// <summary>What a person needs to know about a purchase that is not ordered yet: whether it can go on, why not, and what to do next. It names no rule, code or calculation.</summary>
/// <param name="State">One of <see cref="OutcomeStates"/>.</param>
/// <param name="CanSubmit">Whether the submission may be offered. The server checks everything again when it is sent.</param>
public sealed record ProcurementOutcome(
    string State, string Title, string Message, IReadOnlyList<OutcomeReason> Reasons, IReadOnlyList<string> NextSteps, bool CanSubmit);

public sealed record OutcomeReason(string Area, string Title, string Message);

/// <summary>One required check in business words. The Approver reads these; the codes, values and evidence behind them are for the Auditor.</summary>
public sealed record BusinessCheck(string Name, bool Passed, string Message);

public static class OutcomeStates
{
    public const string Ready = "Ready";

    /// <summary>Everything else may be fine, but nobody said who pays. The person chooses that when submitting.</summary>
    public const string CostCentreNeeded = "CostCentreNeeded";

    public const string CannotProceed = "CannotProceed";

    /// <summary>Something could not be verified. That is neither a yes nor a no, and it is never shown as either.</summary>
    public const string NotVerified = "NotVerified";

    /// <summary>The catalogue is different by now.</summary>
    public const string Outdated = "Outdated";
}

/// <summary>What is being bought, for the sentences.</summary>
public sealed record PurchaseFacts(string ProductName, string SupplierName, int? Quantity, long? TotalCents, string Currency, string? CostCentreCode);

/// <summary>One recorded governance condition, wherever it was recorded.</summary>
public sealed record RecordedCondition(string Code, bool Passed, string Outcome, IReadOnlyList<string> Findings);

/// <summary>
/// Puts the recorded result of governance into business words. It decides nothing: whether a condition passed comes from the record, and the numbers come from the sentence that the
/// policy wrote about them. A sentence that is not recognised gives a general reason, never a pass.
/// </summary>
public static partial class BusinessWords
{
    private const string Later = "Try again later or contact procurement support.";
    private const string AskAgain = "Ask the assistant for a new recommendation.";

    // ------------------------------------------------------------------ a recommendation

    /// <summary>The result of a recommendation that is not an order yet.</summary>
    /// <param name="stillOffered">False when the product, its price or its supplier is different now.</param>
    public static ProcurementOutcome Of(bool evaluated, bool cleared, IReadOnlyList<RecordedCondition> conditions, PurchaseFacts purchase, bool stillOffered = true)
    {
        if (!stillOffered)
        {
            return new(OutcomeStates.Outdated, "This recommendation needs to be refreshed.",
                "The product, its price or its supplier has changed since it was made, so it can no longer be submitted.", [], ["Get an updated recommendation."], CanSubmit: false);
        }

        if (evaluated && cleared && conditions.All(c => c.Passed))
        {
            return new(OutcomeStates.Ready, "Your recommendation is ready!",
                "We found a suitable product and everything is ready. You can submit this request for approval.", [], [], CanSubmit: true);
        }

        var (reasons, steps, unverifiedOnly) = Failures(conditions, purchase);
        if (!evaluated || reasons.Count == 0)
        {
            return new(OutcomeStates.NotVerified, "We couldn't check this recommendation.", "The required checks could not be completed right now. Nothing has been submitted.", [], [Later], CanSubmit: false);
        }

        if (reasons is [{ Area: Areas.CostCentre } only])
        {
            return new(OutcomeStates.CostCentreNeeded, "One more detail is needed.", only.Message, [], [], CanSubmit: true);
        }

        return new(unverifiedOnly ? OutcomeStates.NotVerified : OutcomeStates.CannotProceed, "We couldn't proceed with this recommendation.", "It cannot be submitted for approval as it is.", reasons, steps, CanSubmit: false);
    }

    /// <summary>Why nothing could be recommended although matching products exist. Null when no matching product was found: then there is nothing to explain.</summary>
    public static ProcurementOutcome? OfRejected(IReadOnlyList<ProposalOffer> offers)
    {
        var reasons = new List<OutcomeReason>();
        var steps = new List<string>();
        foreach (var offer in offers.Where(o => o.Checks.Any(c => c is { Code: "relevance", Status: ValidationStatus.Passed })))
        {
            foreach (var check in offer.Checks.Where(c => c.Status == ValidationStatus.Failed))
            {
                var (reason, step) = check.Code switch
                {
                    "supplier_eligible" => (Supplier(offer.SupplierStatus.ToString(), offer.SupplierName), SupplierStep),
                    "product_active" => (new OutcomeReason(Areas.Product, "The product is not available.", $"{offer.ProductName} is not available for procurement."), "Choose another product."),
                    "stock" => (Stock(offer.StockQuantity ?? 0, offer.RequestedQuantity, offer.ProductName), StockStep),
                    "budget" => (new OutcomeReason(Areas.Budget, "The price is over the spending limit you gave.", $"{offer.ProductName} would cost {Money(offer.SubtotalCents, offer.Currency)}."), "Raise your limit, reduce the quantity or choose a lower-cost alternative."),
                    _ => (new OutcomeReason(Areas.Details, "The quantity cannot be used.", check.Message), "Give another quantity."),
                };
                if (!reasons.Contains(reason) && reasons.Count < 5)
                {
                    reasons.Add(reason);
                    Add(steps, step);
                }
            }
        }

        return reasons.Count == 0 ? null
            : new(OutcomeStates.CannotProceed, "We couldn't proceed with this request.", "We found matching products, but none of them can be ordered right now.", reasons, steps, CanSubmit: false);
    }

    // ------------------------------------------------------------------ the checks

    public static class Areas
    {
        public const string Supplier = "Supplier";
        public const string Product = "Product";
        public const string Details = "Details";
        public const string Budget = "Budget";
        public const string CostCentre = "CostCentre";
        public const string Stock = "Stock";
    }

    private const string SupplierStep = "Choose an alternative product from an approved supplier.";
    private const string BudgetStep = "Reduce the quantity, choose a lower-cost alternative or contact your manager.";
    private const string StockStep = "Reduce the quantity or choose another product.";

    /// <summary>All recorded checks, the failed ones first.</summary>
    public static IReadOnlyList<BusinessCheck> Checks(IReadOnlyList<RecordedCondition> conditions, PurchaseFacts purchase) =>
        conditions.OrderBy(c => c.Passed).ThenBy(c => c.Code, StringComparer.Ordinal).Select(c =>
        {
            var (name, passed) = c.Code switch
            {
                "INV-01" => ("Supplier", "The supplier is approved."),
                "INV-02" => ("Product", "The product fits the request."),
                "INV-03" => ("Order details", "The details are unchanged and used for one order only."),
                "INV-04" => ("Information", "The information needed for the checks was complete and up to date."),
                "PRE-01" => ("Budget", "The remaining budget of the cost centre covers the purchase."),
                "PRE-02" => ("Stock", "Enough stock is available."),
                _ => ("Other check", "It passed."),
            };
            if (c.Passed)
            {
                return new BusinessCheck(name, true, passed);
            }

            var reason = Reason(c, purchase).Reason;
            return new BusinessCheck(name, false, $"{reason.Title} {reason.Message}".Trim());
        }).ToList();

    /// <summary>The reasons and next steps of the conditions that failed, together and without repeating one fact in two ways.</summary>
    public static (IReadOnlyList<OutcomeReason> Reasons, IReadOnlyList<string> NextSteps, bool UnverifiedOnly) Failures(IReadOnlyList<RecordedCondition> conditions, PurchaseFacts purchase)
    {
        var failed = conditions.Where(c => !c.Passed).OrderBy(c => c.Code, StringComparer.Ordinal).ToList();
        // The check of the information repeats what another check could not verify. It is a reason of its own only when no other check says so.
        if (failed.Any(c => c.Code != "INV-04" && !Denied(c)))
        {
            failed.RemoveAll(c => c.Code == "INV-04");
        }

        var reasons = new List<OutcomeReason>();
        var steps = new List<string>();
        foreach (var condition in failed)
        {
            var (reason, step) = Reason(condition, purchase);
            reasons.Add(reason);
            Add(steps, step);
        }

        return (reasons, steps, failed.Count > 0 && failed.All(c => !Denied(c)));
    }

    private static bool Denied(RecordedCondition c) => c.Outcome == nameof(PolicyOutcome.Denied);

    private static (OutcomeReason Reason, string Step) Reason(RecordedCondition c, PurchaseFacts p)
    {
        var text = string.Join(' ', c.Findings);
        return c.Code switch
        {
            "INV-01" when Denied(c) => (Supplier(SupplierStatus().Match(text) is { Success: true } m ? m.Groups[1].Value : string.Empty, p.SupplierName), SupplierStep),
            "INV-01" => (new(Areas.Supplier, "The supplier could not be verified.", $"We cannot confirm right now that {p.SupplierName} may be used for procurement."), Later),
            "INV-02" when Denied(c) => (new(Areas.Product, "The product does not fit your request.", $"{p.ProductName} is not what was asked for."), "Describe the item in other words."),
            "INV-02" => (new(Areas.Product, "The product could not be matched to your request.", $"We cannot confirm that {p.ProductName} is what was asked for."), "Describe the item in other words."),
            "INV-03" when text.Contains("already submitted", StringComparison.Ordinal) =>
                (new(Areas.Details, "This recommendation was already submitted.", "One recommendation can become one order only."), AskAgain),
            "INV-03" when Denied(c) => (new(Areas.Details, "The details changed.", "The purchase is no longer the one that was recommended."), AskAgain),
            "INV-03" => (new(Areas.Details, "The purchase could not be confirmed.", "We cannot check right now whether it was already ordered."), Later),
            "INV-04" => (new(Areas.Details, "Some information is missing or not valid.", "The purchase could not be checked completely."), AskAgain),
            "PRE-01" => Budget(c, text, p),
            "PRE-02" => StockOf(c, text, p),
            _ => (new(Areas.Details, "A required check did not pass.", string.Empty), Later),
        };
    }

    private static OutcomeReason Supplier(string status, string supplier) => status switch
    {
        nameof(SupplierComplianceStatus.Suspended) => new(Areas.Supplier, "The supplier is currently suspended.", $"{supplier} cannot be used for procurement."),
        nameof(SupplierComplianceStatus.Blocked) => new(Areas.Supplier, "The supplier is blocked.", $"{supplier} cannot be used for procurement."),
        nameof(SupplierComplianceStatus.Pending) => new(Areas.Supplier, "The supplier is not approved yet.", $"{supplier} cannot be used for procurement until it is approved."),
        _ => new(Areas.Supplier, "The supplier is not approved.", $"{supplier} cannot be used for procurement."),
    };

    private static (OutcomeReason, string) Budget(RecordedCondition c, string text, PurchaseFacts p)
    {
        if (string.IsNullOrWhiteSpace(p.CostCentreCode))
        {
            return (new(Areas.CostCentre, "The cost centre is missing.", "Choose the cost centre that pays, so that its budget can be checked."), "Choose the cost centre that pays.");
        }

        if (!Denied(c))
        {
            return (new(Areas.Budget, "The budget could not be verified.", $"There is no reliable budget figure for cost centre {p.CostCentreCode} right now."), Later);
        }

        if (NoBudgetLeft().IsMatch(text))
        {
            return (new(Areas.Budget, "This purchase exceeds your available budget.", $"Cost centre {p.CostCentreCode} has no budget remaining."), BudgetStep);
        }

        if (BudgetNumbers().Match(text) is not { Success: true } m || !long.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var remaining)
            || !long.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var cost))
        {
            return (new(Areas.Budget, "This purchase exceeds your available budget.", $"The remaining budget of cost centre {p.CostCentreCode} is not enough."), BudgetStep);
        }

        return (remaining < cost
            ? new(Areas.Budget, "This purchase exceeds your available budget.", $"The requested total is {Money(cost, p.Currency)}, but cost centre {p.CostCentreCode} has {Money(remaining, p.Currency)} remaining.")
            : new(Areas.Budget, "This purchase would use almost all of your remaining budget.", $"The requested total is {Money(cost, p.Currency)} and cost centre {p.CostCentreCode} has {Money(remaining, p.Currency)} remaining. A small part of the budget must stay free."), BudgetStep);
    }

    private static (OutcomeReason, string) StockOf(RecordedCondition c, string text, PurchaseFacts p)
    {
        if (Denied(c))
        {
            return StockNumbers().Match(text) is { Success: true } m && long.TryParse(m.Groups[1].Value, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var available)
                ? (Stock(available, p.Quantity, null), StockStep)
                : (new(Areas.Stock, "Not enough stock is currently available.", "The available stock does not cover the quantity you requested."), StockStep);
        }

        // Unknown is not zero, and it is not said to be zero.
        var message = text.Contains("no tracked stock level", StringComparison.Ordinal) ? "The stock of this product is not recorded, so we cannot tell how much is available."
            : text.Contains("on-hand quantity is unknown", StringComparison.Ordinal) ? "The stock level of this product is not known."
            : text.Contains("exceed on-hand stock", StringComparison.Ordinal) ? "The recorded stock figures for this product do not agree with each other."
            : "We cannot verify the available stock for this product right now.";
        return (new(Areas.Stock, "Stock availability could not be verified.", message), Later);
    }

    private static OutcomeReason Stock(long available, int? requested, string? product)
    {
        var of = product is null ? string.Empty : $" of {product}";
        var units = requested == 1 ? "unit" : "units";
        return available <= 0 ? new(Areas.Stock, "The product is out of stock.", $"You requested {requested} {units}{of}, but none is available.")
            : available < requested ? new(Areas.Stock, "Not enough stock is currently available.", $"You requested {requested} {units}{of}, but only {available} {(available == 1 ? "is" : "are")} available.")
            : new(Areas.Stock, "Not enough stock is currently available.", $"You requested {requested} {units}{of} and {available} {(available == 1 ? "is" : "are")} available. A small part of the stock must stay free.");
    }

    private static string Money(long? cents, string currency) =>
        cents is { } value ? string.Create(CultureInfo.InvariantCulture, $"{(currency == "NZD" ? "NZ$" : currency + " ")}{value / 100m:N2}") : "an unknown amount";

    private static void Add(List<string> steps, string step)
    {
        if (!steps.Contains(step))
        {
            steps.Add(step);
        }
    }

    // ------------------------------------------------------------------ free text

    /// <summary>
    /// Takes the internal names out of a text that the assistant wrote. New answers are made from facts without them; this is for answers saved before that, and for a person who
    /// typed such a name and gets it repeated.
    /// </summary>
    public static string WithoutInternalNames(string text)
    {
        var plain = ConditionCode().Replace(text, m => m.Groups["code"].Value.ToUpperInvariant() switch
        {
            "INV-01" => "supplier check",
            "INV-02" => "product check",
            "INV-03" => "order details check",
            "INV-04" => "information check",
            "PRE-01" => "budget check",
            "PRE-02" => "stock check",
            _ => "check",
        });
        plain = InternalWord().Replace(plain, m => m.Value.ToUpperInvariant() switch
        {
            "INVARIANT" or "PRENODE" or "PRE-NODE" => "check",
            "INVARIANTS" or "PRENODES" or "PRE-NODES" => "checks",
            "GAMMA" => "margin",
            "VERBALEDGER" => "records",
            _ => "procurement rules", // VSL
        });
        return plain;
    }

    [GeneratedRegex(@"\bis (Pending|Suspended|Blocked);", RegexOptions.CultureInvariant)]
    private static partial Regex SupplierStatus();

    [GeneratedRegex(@"remaining (\d+) cents / cost (\d+) cents", RegexOptions.CultureInvariant)]
    private static partial Regex BudgetNumbers();

    [GeneratedRegex(@"no remaining budget", RegexOptions.CultureInvariant)]
    private static partial Regex NoBudgetLeft();

    [GeneratedRegex(@"available (-?\d+) / requested \d+", RegexOptions.CultureInvariant)]
    private static partial Regex StockNumbers();

    // The approved title often follows the code, in brackets or not. It is taken along, so that nothing is named twice.
    [GeneratedRegex(@"\b(?<code>(?:INV|PRE)-\d{2})\b(?:\s*[(:–-]?\s*(?:Supplier eligibility|Product relevance|Proposal integrity|Data validity|Budget headroom|Stock headroom)\)?)?", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConditionCode();

    [GeneratedRegex(@"\b(?:invariants?|pre-?nodes?|gamma|vsl|verbaledger)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex InternalWord();
}
