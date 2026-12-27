using Procurement.Core.Domain.Enums;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Policies;

public class SupplierEligibilityPolicyTests
{
    private static SupplierEligibilityPolicy Policy() => new(Options());

    private static GovernanceCandidate With(EvidenceResult<SupplierEligibilityEvidence> supplier)
    {
        var p = Proposal();
        return Candidate(p, Bundle(p) with { Supplier = supplier });
    }

    [Fact]
    public void Approved_supplier_is_allowed()
    {
        var result = Policy().Evaluate(Candidate());
        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.Equal(GovernancePolicyNames.SupplierEligibility, result.PolicyId);
    }

    [Theory]
    [InlineData(SupplierComplianceStatus.Pending)]
    [InlineData(SupplierComplianceStatus.Suspended)]
    [InlineData(SupplierComplianceStatus.Blocked)]
    public void Not_approved_supplier_is_denied_without_a_terminal_state(SupplierComplianceStatus status)
    {
        var p = Proposal();
        var result = Policy().Evaluate(With(Avail(Supplier(p, status))));
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("supplier.not_approved"));
        Assert.Null(result.TerminalState);
    }

    [Fact]
    public void Missing_evidence_fails_closed()
    {
        var result = Policy().Evaluate(With(Missing<SupplierEligibilityEvidence>()));
        Assert.Equal(PolicyOutcome.InsufficientEvidence, result.Outcome);
        Assert.True(result.HasFinding("supplier.evidence_unavailable"));
        Assert.False(result.IsAllowed);
    }

    [Fact]
    public void Unknown_status_value_fails_closed()
    {
        var p = Proposal();
        var result = Policy().Evaluate(With(Avail(Supplier(p, (SupplierComplianceStatus)99))));
        Assert.False(result.IsAllowed);
        Assert.True(result.HasFinding("supplier.status_invalid"));
    }

    [Fact]
    public void Evidence_for_a_different_supplier_fails_closed()
    {
        var p = Proposal();
        var other = Supplier(p) with { SupplierId = 2 };
        var result = Policy().Evaluate(With(Avail(other)));
        Assert.False(result.IsAllowed);
        Assert.True(result.HasFinding("supplier.supplier_mismatch"));
    }

    [Fact]
    public void Product_that_belongs_to_another_supplier_fails_closed()
    {
        var p = Proposal();
        var other = Supplier(p) with { ProductSupplierId = 2 };
        var result = Policy().Evaluate(With(Avail(other)));
        Assert.False(result.IsAllowed);
        Assert.True(result.HasFinding("supplier.product_supplier_mismatch"));
    }

    [Fact]
    public void Stale_evidence_fails_closed_but_exactly_the_maximum_age_is_fresh()
    {
        var p = Proposal();
        var max = Options().SupplierEvidenceMaxAge;

        var atLimit = Policy().Evaluate(With(Avail(Supplier(p, age: max))));
        Assert.True(atLimit.IsAllowed);

        var pastLimit = Policy().Evaluate(With(Avail(Supplier(p, age: max + TimeSpan.FromSeconds(1)))));
        Assert.False(pastLimit.IsAllowed);
        Assert.True(pastLimit.HasFinding("supplier.stale"));
    }

    [Fact]
    public void Evidence_without_metadata_or_timestamp_fails_closed()
    {
        var p = Proposal();
        var noMeta = Supplier(p) with { Metadata = null };
        var noTime = Supplier(p) with { Metadata = new EvidenceMetadata("x", null) };
        Assert.False(Policy().Evaluate(With(Avail(noMeta))).IsAllowed);
        Assert.True(Policy().Evaluate(With(Avail(noTime))).HasFinding("supplier.timestamp_missing"));
    }
}
