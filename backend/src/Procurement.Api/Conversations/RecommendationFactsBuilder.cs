using System.Globalization;
using Procurement.Api.Agent;
using Procurement.Api.Presentation;
using Procurement.Core.Domain.Enums;

namespace Procurement.Api.Conversations;

/// <summary>
/// Turns a saved recommendation into the facts that a follow-up question is answered from. Everything comes from what the server recorded at the time. Ids of people, hashes, decision
/// ids and the names of the internal rules are left out: no answer needs them.
/// </summary>
public static class RecommendationFactsBuilder
{
    public static RecommendationFacts From(ProcurementRunResponse run, SubmittedOrderReference? order, bool stillOffered)
    {
        ArgumentNullException.ThrowIfNull(run);
        var offer = run.Proposal!.Recommended;
        return new RecommendationFacts(
            offer.ProductName, offer.Sku, offer.CategoryName, offer.SupplierName, offer.SupplierStatus.ToString(), offer.RequestedQuantity,
            $"{Money(offer.UnitPriceCents, offer.Currency)} per {offer.UnitOfMeasure}", offer.TotalCents is { } total ? Money(total, offer.Currency) : null, offer.StockQuantity,
            run.Proposal.Alternatives.Select(a => $"{a.ProductName} from {a.SupplierName}{(a.TotalCents is { } t ? ", " + Money(t, a.Currency) : string.Empty)}").ToList(),
            offer.Checks.Select(c => $"{c.Status}: {c.Message}").ToList(),
            order is null ? RequesterRunView.OutcomeOf(run, stillOffered) : null,
            BusinessWords.Checks(RequesterRunView.Conditions(run), RequesterRunView.Purchase(run)),
            run.Proposal.Unknowns,
            order is null ? null : new OrderFacts(order.OrderNumber, order.Status, Meaning(order.Status)));
    }

    private static string Money(long cents, string currency) => string.Create(CultureInfo.InvariantCulture, $"{currency} {cents / 100m:N2}");

    private static string Meaning(string status) => Enum.TryParse<OrderStatus>(status, out var known) ? known switch
    {
        OrderStatus.Draft or OrderStatus.Submitted or OrderStatus.GovernancePending => "its required checks are not finished. Nobody has approved it.",
        OrderStatus.GovernanceDenied => "it did not pass a required check, so it is closed. It cannot be approved or executed.",
        OrderStatus.PendingApproval => "it waits for a human approver. It is not approved.",
        OrderStatus.Approved => "a human approver approved it. Its simulated execution has not started.",
        OrderStatus.Rejected => "a human approver rejected it.",
        OrderStatus.ExecutionPending or OrderStatus.Executing => "it is approved and its simulated execution has started.",
        OrderStatus.Executed => "its execution was simulated. No supplier was contacted and no money moved.",
        OrderStatus.ExecutionFailed => "it is approved, but its simulated execution failed and can be tried again.",
        OrderStatus.Cancelled => "the requester cancelled it.",
        _ => "its status is " + status + ".",
    } : "its status is " + status + ".";
}
