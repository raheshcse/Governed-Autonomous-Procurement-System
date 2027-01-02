using Procurement.Api.Presentation;

namespace Procurement.Api.Tests.Orders;

/// <summary>
/// The words for a recorded result. That the sentences of the real policies are understood is tested through the real API (RoleVisibilityTests); here it is about records that are
/// incomplete, old or not known: they must never read like a pass, and never like a fact that was not recorded.
/// </summary>
public sealed class BusinessWordsTests
{
    private static readonly PurchaseFacts Purchase = new("Mop heads", "Northland Cleaning Co", 20, 500_000, "NZD", "MFG-001");

    private static RecordedCondition Denied(string code, params string[] findings) => new(code, false, "Denied", findings);

    private static RecordedCondition Unknown(string code, params string[] findings) => new(code, false, "InsufficientEvidence", findings);

    private static RecordedCondition Passed(string code) => new(code, true, "Allowed", []);

    private static string Reason(RecordedCondition condition)
    {
        var outcome = BusinessWords.Of(true, false, [condition], Purchase);
        Assert.False(outcome.CanSubmit);
        var reason = Assert.Single(outcome.Reasons);
        return $"{reason.Title} {reason.Message}";
    }

    [Theory]
    [InlineData("Suspended", "The supplier is currently suspended. Northland Cleaning Co cannot be used for procurement.")]
    [InlineData("Blocked", "The supplier is blocked. Northland Cleaning Co cannot be used for procurement.")]
    [InlineData("Pending", "The supplier is not approved yet. Northland Cleaning Co cannot be used for procurement until it is approved.")]
    [InlineData("SomethingNew", "The supplier is not approved. Northland Cleaning Co cannot be used for procurement.")]
    public void The_supplier_status_is_named_when_it_is_known(string status, string expected) =>
        Assert.Equal(expected, Reason(Denied("INV-01", $"Supplier 7 is {status}; only Approved suppliers may be proposed.")));

    [Fact]
    public void The_amounts_are_those_of_the_record()
    {
        Assert.Equal("This purchase exceeds your available budget. The requested total is NZ$5,000.00, but cost centre MFG-001 has NZ$3,500.00 remaining.",
            Reason(Denied("PRE-01", "Budget headroom 0.7 (remaining 350000 cents / cost 500000 cents) must be greater than 1.1.")));
        Assert.Equal("Not enough stock is currently available. You requested 20 units, but only 8 are available.", Reason(Denied("PRE-02", "Stock headroom 0.4 (available 8 / requested 20) must be greater than 1.1.")));
        Assert.Equal("The product is out of stock. You requested 20 units, but none is available.", Reason(Denied("PRE-02", "Stock headroom 0 (available 0 / requested 20) must be greater than 1.1.")));
    }

    [Fact]
    public void A_sentence_that_is_not_recognised_gives_a_general_reason_without_invented_numbers()
    {
        Assert.Equal("This purchase exceeds your available budget. The remaining budget of cost centre MFG-001 is not enough.", Reason(Denied("PRE-01", "Written in another way.")));
        Assert.Equal("Not enough stock is currently available. The available stock does not cover the quantity you requested.", Reason(Denied("PRE-02")));
        Assert.StartsWith("A required check did not pass.", Reason(Denied("NEW-01", "Internal text that nobody has put into words.")));
    }

    [Theory]
    [InlineData("INV-01", "The supplier could not be verified.")]
    [InlineData("PRE-01", "The budget could not be verified.")]
    [InlineData("PRE-02", "Stock availability could not be verified.")]
    public void Missing_evidence_is_neither_a_yes_nor_a_no(string code, string expected)
    {
        var outcome = BusinessWords.Of(true, false, [Unknown(code), Unknown("INV-04", "x")], Purchase);
        Assert.Equal((OutcomeStates.NotVerified, false, expected), (outcome.State, outcome.CanSubmit, Assert.Single(outcome.Reasons).Title));
    }

    [Theory]
    [InlineData(false, false)] // governance did not run
    [InlineData(true, false)] // it ran and did not clear, but no condition says why
    [InlineData(false, true)] // cannot happen; must still not be ready
    public void A_result_without_reasons_is_not_ready(bool evaluated, bool cleared)
    {
        var outcome = BusinessWords.Of(evaluated, cleared, [], Purchase);
        Assert.Equal((OutcomeStates.NotVerified, false), (outcome.State, outcome.CanSubmit));
    }

    [Fact]
    public void A_cleared_result_with_a_failed_condition_is_not_ready() =>
        Assert.False(BusinessWords.Of(true, true, [Passed("INV-01"), Denied("PRE-02")], Purchase).CanSubmit);

    [Fact]
    public void A_missing_cost_centre_can_be_added_but_only_when_nothing_else_is_wrong()
    {
        var noCostCentre = Purchase with { CostCentreCode = null };
        Assert.Equal((OutcomeStates.CostCentreNeeded, true), (BusinessWords.Of(true, false, [Unknown("PRE-01"), Unknown("INV-04")], noCostCentre) is var one ? (one.State, one.CanSubmit) : default));
        var two = BusinessWords.Of(true, false, [Unknown("PRE-01"), Denied("INV-01", "Supplier 7 is Suspended; only")], noCostCentre);
        Assert.Equal((OutcomeStates.CannotProceed, false, 2), (two.State, two.CanSubmit, two.Reasons.Count));
    }

    [Theory]
    [InlineData("INV-04 Data validity failed", "information check failed")]
    [InlineData("the check PRE-01 (Budget headroom) passed", "the check budget check passed")]
    [InlineData("I recommend 2 INVERTERS and a preheater", "I recommend 2 INVERTERS and a preheater")]
    [InlineData("Your invoice INV-2024 is not mine to see", "Your invoice INV-2024 is not mine to see")]
    public void Only_the_internal_names_are_taken_out_of_a_text(string text, string expected) => Assert.Equal(expected, BusinessWords.WithoutInternalNames(text));
}
