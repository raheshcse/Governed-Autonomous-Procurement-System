using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Procurement.Api.GovernanceAudit;
using Procurement.Governance.Models;

namespace Procurement.Api.Tests.GovernanceAudit;

/// <summary>Phase 2, owner instruction 2: the stored template follows data minimisation. Keys AND values are checked. T2-05 to T2-09.</summary>
public class AuditRecordBuilderTests
{
    private const string Id = "11111111-2222-3333-4444-555555555555";
    private static readonly string ConfigHash = new('c', 64);

    private static JsonElement[] Records(AuditRecordBuildResult result) =>
        JsonDocument.Parse(result.Records!.Json).RootElement.EnumerateArray().Select(e => e.Clone()).ToArray();

    [Fact]
    public async Task An_evaluated_decision_gives_six_conditions_and_one_summary_in_the_approved_order()
    {
        var decision = await Decisions.EvaluateAsync();

        var result = AuditRecordBuilder.Build(Id, decision, ConfigHash);

        Assert.True(result.Succeeded, result.Problem);
        var records = Records(result);
        Assert.Equal(7, records.Length);
        Assert.Equal(new[] { "INV-03", "INV-01", "INV-02", "INV-04", "PRE-01", "PRE-02" }, records.Take(6).Select(r => r.GetProperty("conditionCode").GetString()));
        Assert.Equal(new[] { 1, 2, 3, 4, 5, 6 }, records.Take(6).Select(r => r.GetProperty("conditionOrder").GetInt32()));
        var summary = records[6];
        Assert.Equal("summary", summary.GetProperty("recordType").GetString());
        Assert.Equal("Allowed", summary.GetProperty("governanceOutcome").GetString());
        Assert.True(summary.GetProperty("recommendationOnly").GetBoolean());
        Assert.False(summary.GetProperty("procurementApproved").GetBoolean());
        Assert.False(summary.GetProperty("purchaseOrderCreated").GetBoolean());
        Assert.All(records, r => Assert.Equal(Id, r.GetProperty("governanceDecisionId").GetString()));
        Assert.All(records, r => Assert.Equal(decision.SealedProposalHash, r.GetProperty("sealedProposalHash").GetString()));
    }

    [Fact]
    public async Task Every_key_is_on_the_allow_list_and_the_keys_are_sorted()
    {
        var decision = await Decisions.EvaluateAsync();
        var result = AuditRecordBuilder.Build(Id, decision, ConfigHash);

        foreach (var record in Records(result))
        {
            var keys = record.EnumerateObject().Select(p => p.Name).ToArray();
            Assert.All(keys, k => Assert.Contains(k, AuditRecordBuilder.AllowedKeys));
            Assert.Equal(keys.OrderBy(k => k, StringComparer.Ordinal), keys);
        }
    }

    [Fact]
    public async Task The_template_is_deterministic_and_its_hash_is_the_sha256_of_its_text()
    {
        var decision = await Decisions.EvaluateAsync();

        var a = AuditRecordBuilder.Build(Id, decision, ConfigHash).Records!;
        var b = AuditRecordBuilder.Build(Id, decision, ConfigHash).Records!;

        Assert.Equal(a.Json, b.Json);
        Assert.Equal(a.Hash, b.Hash);
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(a.Json))).ToLowerInvariant(), a.Hash);
        Assert.Equal(7, a.RecordCount);
    }

    [Fact]
    public async Task Request_text_names_and_other_free_text_never_reach_the_template()
    {
        var evidence = new FakeEvidence { CostCentreExists = code => code == "MFG-001" };
        var proposal = Decisions.Proposal() with
        {
            OriginalRequest = "MARKER-REQUEST-TEXT please buy",
            ItemDescription = "MARKER-ITEM-DESCRIPTION",
            ConversationId = "MARKER-CONVERSATION-ID",
            CategoryName = "MARKER-CATEGORY",
            Sku = "MARKER-SKU",
            ProductName = "MARKER-PRODUCT-NAME",
            SupplierName = "MARKER-SUPPLIER-NAME",
            CostCentreCode = "MARKER-COST-CENTRE", // not a real cost centre, so it must be stored as "unmatched"
        };
        var decision = await Decisions.EvaluateAsync(evidence, proposal);

        var json = AuditRecordBuilder.Build(Id, decision, ConfigHash).Records!.Json;

        Assert.DoesNotContain("MARKER", json);
        Assert.Contains("\"costCentre\":\"unmatched\"", json);
        // Finding MESSAGES (free text for people) are not stored. Only finding CODES are.
        Assert.All(decision.Conditions.SelectMany(c => c.Findings), f => Assert.DoesNotContain(f.Message, json));
    }

    [Fact]
    public async Task A_cost_centre_is_stored_only_when_a_real_budget_allocation_was_found_for_it()
    {
        var found = await Decisions.EvaluateAsync(new FakeEvidence { CostCentreExists = c => c == "MFG-001" }, Decisions.Proposal() with { CostCentreCode = "MFG-001" });
        var notFound = await Decisions.EvaluateAsync(new FakeEvidence { CostCentreExists = _ => false }, Decisions.Proposal() with { CostCentreCode = "MFG-001" });

        Assert.Contains("\"costCentre\":\"MFG-001\"", AuditRecordBuilder.Build(Id, found, ConfigHash).Records!.Json);
        Assert.Contains("\"costCentre\":\"unmatched\"", AuditRecordBuilder.Build(Id, notFound, ConfigHash).Records!.Json);
    }

    [Fact]
    public async Task Missing_evidence_is_absent_from_the_record_and_never_written_as_zero()
    {
        var decision = await Decisions.EvaluateAsync(new FakeEvidence { BudgetKnown = false });

        var result = AuditRecordBuilder.Build(Id, decision, ConfigHash);

        var records = Records(result);
        Assert.Equal(7, records.Length);
        var pre01 = records.Single(r => r.TryGetProperty("conditionCode", out var c) && c.GetString() == "PRE-01");
        Assert.Equal("InsufficientEvidence", pre01.GetProperty("outcome").GetString());
        Assert.False(pre01.TryGetProperty("allocatedCents", out _));
        Assert.False(pre01.TryGetProperty("committedCents", out _));
        Assert.False(pre01.TryGetProperty("remainingBudgetCents", out _));
        Assert.False(pre01.TryGetProperty("gammaHat", out _));
        Assert.True(records[6].GetProperty("evidenceAvailableCount").GetInt32() < records[6].GetProperty("evidenceTotalCount").GetInt32());
        Assert.Equal("Denied", records[6].GetProperty("governanceOutcome").GetString());
    }

    [Fact]
    public async Task A_denied_decision_records_the_denial_and_the_finding_codes()
    {
        var decision = await Decisions.EvaluateAsync(new FakeEvidence { SupplierStatus = Procurement.Core.Domain.Enums.SupplierComplianceStatus.Suspended });

        var records = Records(AuditRecordBuilder.Build(Id, decision, ConfigHash));

        var inv01 = records.Single(r => r.TryGetProperty("conditionCode", out var c) && c.GetString() == "INV-01");
        Assert.False(inv01.GetProperty("passed").GetBoolean());
        Assert.Equal("Denied", inv01.GetProperty("outcome").GetString());
        Assert.NotEmpty(inv01.GetProperty("findingCodes").GetString()!);
        Assert.Equal("Denied", records[6].GetProperty("governanceOutcome").GetString());
        Assert.True(records[6].GetProperty("failedConditionCount").GetInt32() >= 1);
    }

    [Fact]
    public void An_evaluation_error_is_one_record_with_no_outcome_no_hash_and_no_time()
    {
        var result = AuditRecordBuilder.BuildEvaluationError(Id, "run-9");

        var record = Assert.Single(Records(result));
        Assert.Equal("evaluation_error", record.GetProperty("recordType").GetString());
        Assert.False(record.TryGetProperty("governanceOutcome", out _));
        Assert.False(record.TryGetProperty("sealedProposalHash", out _));
        Assert.False(record.TryGetProperty("evaluatedAt", out _));
        Assert.All(record.EnumerateObject().Select(p => p.Name), k => Assert.Contains(k, AuditRecordBuilder.AllowedKeys));
        Assert.False(record.GetProperty("procurementApproved").GetBoolean());
    }

    // ---------- value rules (T2-09): keys are checked, and so are VALUES ----------

    public static IEnumerable<object?[]> BadValues() => new[]
    {
        new object?[] { "gammaHat", double.NaN },
        new object?[] { "gammaHat", double.PositiveInfinity },
        new object?[] { "gammaHat", double.NegativeInfinity },
        new object?[] { "requestedQuantity", 5m },                                  // decimal
        new object?[] { "evaluatedAt", DateTimeOffset.UtcNow },                     // a time object, not text
        new object?[] { "governanceDecisionId", Guid.NewGuid() },                   // a Guid, not text
        new object?[] { "findingCodes", new[] { "a", "b" } },                       // array
        new object?[] { "findingCodes", new Dictionary<string, string> { ["a"] = "b" } }, // nested object
        new object?[] { "governanceDecisionId", "bad \uD800 surrogate" },           // lone surrogate
        new object?[] { "governanceDecisionId", "has space and ünïcode" },          // outside the pattern
        new object?[] { "runId", new string('x', 65) },                             // too long
        new object?[] { "sealedProposalHash", "ABCDEF" },                           // not a hash
        new object?[] { "conditionOrder", "3" },                                    // wrong type
        new object?[] { "passed", 1 },                                              // wrong type
        new object?[] { "costCentre", "line one\nline two" },                       // control character
        new object?[] { "outcome", "Approved" },                                    // not an allowed value
        new object?[] { "recordType", null },
        new object?[] { "requestText", "free text" },                               // unknown key
        new object?[] { "message", "free text" },                                   // unknown key
        new object?[] { "exception", "System.InvalidOperationException: secret" },  // unknown key
    };

    [Theory]
    [MemberData(nameof(BadValues))]
    public void An_unsafe_key_or_value_is_refused_and_the_reason_never_repeats_the_value(string key, object? value)
    {
        var problem = AuditRecordBuilder.CheckValue(key, value);

        Assert.NotNull(problem);
        Assert.DoesNotContain("secret", problem);
        Assert.DoesNotContain("free text", problem);
        Assert.DoesNotContain("ünïcode", problem);
    }

    [Theory]
    [InlineData("conditionOrder", 3)]
    [InlineData("passed", true)]
    [InlineData("gammaHat", 1.25)]
    [InlineData("allocatedCents", 5000L)]
    [InlineData("costCentre", "MFG-001")]
    [InlineData("findingCodes", "budget.insufficient_headroom,stock.quantity_invalid")]
    public void Safe_values_are_accepted(string key, object value) => Assert.Null(AuditRecordBuilder.CheckValue(key, value));

    [Fact]
    public async Task A_decision_with_a_non_finite_number_gives_no_template_and_names_a_problem()
    {
        var decision = await Decisions.EvaluateAsync();
        var broken = decision with
        {
            Conditions = decision.Conditions.Select((c, i) => i == 4 ? c with { GammaHat = double.NaN } : c).ToArray(),
        };

        var result = AuditRecordBuilder.Build(Id, broken, ConfigHash);

        Assert.False(result.Succeeded);
        Assert.Null(result.Records);
        Assert.NotNull(result.Problem);
    }

    [Fact]
    public async Task Conditions_in_the_wrong_order_or_with_one_missing_give_no_template()
    {
        var decision = await Decisions.EvaluateAsync();

        Assert.False(AuditRecordBuilder.Build(Id, decision with { Conditions = decision.Conditions.Take(5).ToArray() }, ConfigHash).Succeeded);
        Assert.False(AuditRecordBuilder.Build(Id, decision with { Conditions = decision.Conditions.Reverse().ToArray() }, ConfigHash).Succeeded);
    }

    [Fact]
    public async Task A_number_that_cannot_be_read_gives_no_template_instead_of_an_exception()
    {
        var decision = await Decisions.EvaluateAsync();
        var broken = decision with
        {
            Conditions = decision.Conditions.Select(c => c.Code == "PRE-01"
                ? c with { Evidence = new Dictionary<string, string>(c.Evidence) { ["allocatedCents"] = "not-a-number" } }
                : c).ToArray(),
        };

        var result = AuditRecordBuilder.Build(Id, broken, ConfigHash);

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task A_missing_specification_name_gives_no_template()
    {
        var decision = await Decisions.EvaluateAsync();

        Assert.False(AuditRecordBuilder.Build(Id, decision with { SpecificationName = "" }, ConfigHash).Succeeded);
        Assert.False(AuditRecordBuilder.Build(Id, decision with { SpecificationVersion = "bad\nversion" }, ConfigHash).Succeeded);
        Assert.False(AuditRecordBuilder.Build(Id, decision, "not-a-hash").Succeeded);
    }

    [Fact]
    public void The_allow_list_holds_no_key_that_looks_like_free_text_or_a_name()
    {
        var forbidden = new[] { "request", "message", "name", "text", "description", "exception", "source", "conversation", "supplier", "product", "sku", "category" };
        var offenders = AuditRecordBuilder.AllowedKeys
            .Where(k => forbidden.Any(f => k.Contains(f, StringComparison.OrdinalIgnoreCase)))
            .Where(k => k is not ("specificationName" or "proposedCostCents" or "requestedQuantity"))
            .ToArray();

        Assert.Empty(offenders);
    }
}
