using System.Text.Json;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using static Procurement.Governance.Tests.GovernanceTestData;

namespace Procurement.Governance.Tests.Policies;

public class ProposalIntegrityPolicyTests
{
    private static readonly ProposalIntegrityPolicy Policy = new();

    public static IEnumerable<object[]> ProtectedFieldChanges() => new[]
    {
        new object[] { "productId", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { ProductId = p.ProductId + 1 }) },
        new object[] { "supplierId", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { SupplierId = p.SupplierId + 1 }) },
        new object[] { "quantity", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { Quantity = p.Quantity + 1 }) },
        new object[] { "unitPrice", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { UnitPriceCents = p.UnitPriceCents + 1 }) },
        new object[] { "currency", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { Currency = "USD" }) },
        new object[] { "total", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { TotalCents = p.TotalCents + 1 }) },
        new object[] { "industry", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { IndustryCode = "retail" }) },
        new object[] { "category", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { CategoryName = "Office Supplies" }) },
        new object[] { "runId", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { RunId = "run-2" }) },
        new object[] { "conversationId", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { ConversationId = "conv-2" }) },
        new object[] { "originalRequest", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { OriginalRequest = "I need 100 safety helmets" }) },
        new object[] { "costCentre", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { CostCentreCode = "CC-999" }) },
        new object[] { "productName", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { ProductName = "Safety Helmet Red" }) },
        new object[] { "supplierName", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { SupplierName = "Beta Safety Supplies" }) },
        new object[] { "sku", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { Sku = "HELM-02" }) },
        new object[] { "unitOfMeasure", (Func<GovernanceProposal, GovernanceProposal>)(p => p with { UnitOfMeasure = "box" }) },
    };

    [Fact]
    public void Unchanged_proposal_is_allowed_and_has_no_terminal_state()
    {
        var result = Policy.Evaluate(Candidate());
        Assert.Equal(PolicyOutcome.Allowed, result.Outcome);
        Assert.Null(result.TerminalState);
    }

    [Theory]
    [MemberData(nameof(ProtectedFieldChanges))]
    public void Modifying_a_protected_field_after_sealing_is_denied_without_a_terminal_state(string field, Func<GovernanceProposal, GovernanceProposal> change)
    {
        var original = Proposal();
        var sealedOriginal = ProposalHasher.Seal(original);
        var tampered = change(original);
        var candidate = new GovernanceCandidate(sealedOriginal, tampered, Bundle(tampered), Now);

        var result = Policy.Evaluate(candidate);

        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("integrity.hash_mismatch"), $"changing {field} must be detected");
        Assert.Null(result.TerminalState);
    }

    [Fact]
    public void Missing_seal_is_denied_without_a_terminal_state()
    {
        var p = Proposal();
        var candidate = new GovernanceCandidate(new SealedProposal(p, null), p, Bundle(p), Now);
        var result = Policy.Evaluate(candidate);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("integrity.seal_malformed"));
        Assert.Null(result.TerminalState);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("ZZZZ")]
    public void Malformed_seal_is_denied_without_a_terminal_state(string hash)
    {
        var p = Proposal();
        var candidate = new GovernanceCandidate(new SealedProposal(p, hash), p, Bundle(p), Now);
        var result = Policy.Evaluate(candidate);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("integrity.seal_malformed"));
        Assert.Null(result.TerminalState);
    }

    [Fact]
    public void Upper_case_hash_is_denied_without_a_terminal_state()
    {
        var p = Proposal();
        var upper = ProposalHasher.Compute(p).ToUpperInvariant();
        var candidate = new GovernanceCandidate(new SealedProposal(p, upper), p, Bundle(p), Now);
        var result = Policy.Evaluate(candidate);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("integrity.seal_malformed"));
        Assert.Null(result.TerminalState);
    }

    [Fact]
    public void Seal_that_does_not_match_its_own_proposal_is_denied_without_a_terminal_state()
    {
        var a = Proposal();
        var b = a with { Quantity = 11, TotalCents = 55000 };
        var wrongSeal = new SealedProposal(b, ProposalHasher.Compute(a));
        var candidate = new GovernanceCandidate(wrongSeal, a, Bundle(a), Now);
        var result = Policy.Evaluate(candidate);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("integrity.seal_inconsistent"));
        Assert.Null(result.TerminalState);
    }

    [Fact]
    public void Hash_is_deterministic_64_lowercase_hex_characters()
    {
        var h1 = ProposalHasher.Compute(Proposal());
        var h2 = ProposalHasher.Compute(Proposal());
        Assert.Equal(h1, h2);
        Assert.Equal(64, h1.Length);
        Assert.True(h1.All(c => (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')));
        Assert.True(ProposalHasher.IsWellFormed(h1));
    }

    [Fact]
    public void Canonical_json_has_ordinal_alphabetical_property_order()
    {
        var json = ProposalCanonicalizer.Canonicalize(Proposal());
        using var doc = JsonDocument.Parse(json);
        var names = doc.RootElement.EnumerateObject().Select(x => x.Name).ToList();
        var sorted = names.OrderBy(n => n, StringComparer.Ordinal).ToList();
        Assert.Equal(sorted, names);
        Assert.Equal("canonicalVersion", names[0]);
        Assert.Contains("unitPriceCents", names);
    }

    [Fact]
    public void Money_and_quantity_are_integers_in_the_canonical_text()
    {
        using var doc = JsonDocument.Parse(ProposalCanonicalizer.Canonicalize(Proposal()));
        var root = doc.RootElement;
        Assert.Equal(JsonValueKind.Number, root.GetProperty("unitPriceCents").ValueKind);
        Assert.Equal(5000L, root.GetProperty("unitPriceCents").GetInt64());
        Assert.Equal(50000L, root.GetProperty("totalCents").GetInt64());
        Assert.Equal(10, root.GetProperty("quantity").GetInt32());
        Assert.DoesNotContain(".", root.GetProperty("totalCents").GetRawText());
    }

    [Fact]
    public void Null_and_empty_string_are_different_content()
    {
        var withNull = Proposal() with { Sku = null };
        var withEmpty = Proposal() with { Sku = string.Empty };
        Assert.NotEqual(ProposalHasher.Compute(withNull), ProposalHasher.Compute(withEmpty));
        Assert.Contains("\"sku\":null", ProposalCanonicalizer.Canonicalize(withNull));
    }

    [Fact]
    public void Different_whitespace_is_different_content_but_equal_unicode_forms_match()
    {
        var plain = Proposal() with { ProductName = "Caf\u00e9 Helmet" };
        var decomposed = Proposal() with { ProductName = "Cafe\u0301 Helmet" };
        var padded = Proposal() with { ProductName = "Caf\u00e9 Helmet " };

        Assert.Equal(ProposalHasher.Compute(plain), ProposalHasher.Compute(decomposed));
        Assert.NotEqual(ProposalHasher.Compute(plain), ProposalHasher.Compute(padded));
    }

    [Fact]
    public void Non_ascii_text_is_escaped_so_the_canonical_text_is_ascii()
    {
        var json = ProposalCanonicalizer.Canonicalize(Proposal() with { SupplierName = "M\u0101ori Supplies" });
        Assert.True(json.All(c => c < 128));
    }

    [Fact]
    public void Seal_without_a_hash_for_unrepresentable_text_is_denied_without_a_terminal_state()
    {
        var bad = Proposal() with { ProductName = "bad\uD800" };
        var sealedWithoutHash = new SealedProposal(bad, null);
        var candidate = new GovernanceCandidate(sealedWithoutHash, bad, Bundle(bad), Now);
        var result = Policy.Evaluate(candidate);
        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("integrity.seal_malformed"));
        Assert.Null(result.TerminalState);
    }

    [Fact]
    public void Invalid_canonicalisation_is_denied_without_a_terminal_state()
    {
        var original = Proposal();
        var bad = original with { ProductName = "bad\uD800" };
        var candidate = new GovernanceCandidate(ProposalHasher.Seal(original), bad, Bundle(bad), Now);

        var result = Policy.Evaluate(candidate);

        Assert.Equal(PolicyOutcome.Denied, result.Outcome);
        Assert.True(result.HasFinding("integrity.canonicalisation_failed"));
        Assert.Null(result.TerminalState);
        Assert.Equal("(not computed)", result.Evidence["currentHash"]);
    }
}
