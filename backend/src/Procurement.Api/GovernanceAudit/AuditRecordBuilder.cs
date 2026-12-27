using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;

namespace Procurement.Api.GovernanceAudit;

/// <summary>The template of the ledger records for one decision, as JSON text, and its SHA-256.</summary>
public sealed record PreparedRecordSet(string Json, string Hash, int RecordCount);

/// <summary>The result of building a template: either a record set, or the reason it could not be built safely. It never carries a governance outcome.</summary>
public sealed record AuditRecordBuildResult(PreparedRecordSet? Records, string? Problem)
{
    public bool Succeeded => Records is not null;
}

/// <summary>
/// Builds the allow-listed record template (A4, data minimisation). Every key must be on the allow-list and every VALUE is checked against a type, a length
/// and a pattern, not only the key. Free text (request text, names, finding messages, exception text, evidence source text, conversation id) is never copied.
/// Values that are only known at write time (the six entry ids, recordedLate, delayReasonCode) are not part of the template.
/// </summary>
public static class AuditRecordBuilder
{
    public const int SchemaVersion = 1;

    /// <summary>The approved evaluation order.</summary>
    public static IReadOnlyList<string> ConditionOrder { get; } = new[] { "INV-03", "INV-01", "INV-02", "INV-04", "PRE-01", "PRE-02" };

    private const string IdPattern = "^[A-Za-z0-9._:-]{1,64}\\z";
    private const string NamePattern = "^[A-Za-z0-9._:/ -]{1,128}\\z";

    private sealed record Rule(Type Type, string? Pattern = null);

    private static readonly Dictionary<string, Rule> Allowed = new(StringComparer.Ordinal)
    {
        ["schemaVersion"] = new(typeof(int)),
        ["recordType"] = new(typeof(string), "^(condition|summary|evaluation_error)\\z"),
        ["governanceDecisionId"] = new(typeof(string), IdPattern),
        ["runId"] = new(typeof(string), IdPattern),
        ["sealedProposalHash"] = new(typeof(string), "^[0-9a-f]{64}\\z"),
        ["specificationName"] = new(typeof(string), NamePattern),
        ["specificationVersion"] = new(typeof(string), NamePattern),
        ["policyConfigurationHash"] = new(typeof(string), "^[0-9a-f]{64}\\z"),
        ["evaluatedAt"] = new(typeof(string), @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?Z\z"),
        ["conditionCode"] = new(typeof(string), "^(INV|PRE)-[0-9]{2}\\z"),
        ["conditionOrder"] = new(typeof(int)),
        ["conditionKind"] = new(typeof(string), "^(Invariant|Precondition)\\z"),
        ["outcome"] = new(typeof(string), "^(Allowed|Denied|InsufficientEvidence)\\z"),
        ["passed"] = new(typeof(bool)),
        ["findingCodes"] = new(typeof(string), "^[a-z0-9_.,]{0,512}\\z"),
        ["gammaHat"] = new(typeof(double)),
        ["requiredGammaHat"] = new(typeof(double)),
        ["terminalState"] = new(typeof(string), "^[A-Za-z0-9_.-]{1,64}\\z"),
        ["costCentre"] = new(typeof(string), "^[A-Za-z0-9_-]{1,32}\\z"),
        ["proposedCostCents"] = new(typeof(long)),
        ["allocatedCents"] = new(typeof(long)),
        ["committedCents"] = new(typeof(long)),
        ["remainingBudgetCents"] = new(typeof(long)),
        ["requestedQuantity"] = new(typeof(long)),
        ["onHandQuantity"] = new(typeof(long)),
        ["reservedQuantity"] = new(typeof(long)),
        ["availableStock"] = new(typeof(long)),
        ["governanceOutcome"] = new(typeof(string), "^(Allowed|Denied|TerminalState)\\z"),
        ["conditionCount"] = new(typeof(int)),
        ["failedConditionCount"] = new(typeof(int)),
        ["evidenceAvailableCount"] = new(typeof(int)),
        ["evidenceTotalCount"] = new(typeof(int)),
        ["recommendationOnly"] = new(typeof(bool)),
        ["procurementApproved"] = new(typeof(bool)),
        ["purchaseOrderCreated"] = new(typeof(bool)),
        ["reasonCode"] = new(typeof(string), "^[A-Z0-9_]{1,64}\\z"),
    };

    /// <summary>The keys that may appear in a record. Exposed so tests can prove nothing else is ever stored.</summary>
    public static IReadOnlyCollection<string> AllowedKeys => Allowed.Keys;

    /// <summary>Builds the seven records of an evaluated decision.</summary>
    public static AuditRecordBuildResult Build(string governanceDecisionId, GovernanceDecision decision, string policyConfigurationHash)
    {
        ArgumentNullException.ThrowIfNull(decision);
        try
        {
            if (decision.Conditions.Count != ConditionOrder.Count
                || !decision.Conditions.Select(c => c.Code).SequenceEqual(ConditionOrder, StringComparer.Ordinal))
            {
                return Fail("the six conditions are not in the approved order");
            }

            var common = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["schemaVersion"] = SchemaVersion,
                ["governanceDecisionId"] = governanceDecisionId,
                ["specificationName"] = decision.SpecificationName,
                ["specificationVersion"] = decision.SpecificationVersion,
                ["policyConfigurationHash"] = policyConfigurationHash,
                ["evaluatedAt"] = decision.EvaluatedAt.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture),
            };
            if (!string.IsNullOrWhiteSpace(decision.RunId))
            {
                common["runId"] = decision.RunId;
            }

            if (ProposalHasher.IsWellFormed(decision.SealedProposalHash))
            {
                common["sealedProposalHash"] = decision.SealedProposalHash!;
            }

            var budgetAllocationAvailable = decision.EvidenceAvailability.Any(e => e.Name == "budget_allocation" && e.Available);
            var records = new List<Dictionary<string, object>>();
            for (var i = 0; i < decision.Conditions.Count; i++)
            {
                var c = decision.Conditions[i];
                var record = new Dictionary<string, object>(common, StringComparer.Ordinal)
                {
                    ["recordType"] = "condition",
                    ["conditionCode"] = c.Code,
                    ["conditionOrder"] = i + 1,
                    ["conditionKind"] = c.Kind.ToString(),
                    ["outcome"] = c.Outcome.ToString(),
                    ["passed"] = c.Passed,
                    ["findingCodes"] = string.Join(',', c.Findings.Select(f => f.Code)),
                };
                if (c.GammaHat is { } g)
                {
                    record["gammaHat"] = g;
                }

                if (c.RequiredGammaHat is { } rg)
                {
                    record["requiredGammaHat"] = rg;
                }

                if (!string.IsNullOrEmpty(c.TerminalStateName))
                {
                    record["terminalState"] = c.TerminalStateName;
                }

                if (c.Code == "PRE-01")
                {
                    AddLong(record, c, "proposalCostCents", "proposedCostCents");
                    AddLong(record, c, "allocatedCents", "allocatedCents");
                    AddLong(record, c, "committedCents", "committedCents");
                    AddLong(record, c, "remainingBudgetCents", "remainingBudgetCents");
                    // The cost centre is typed by the caller. It is stored only if a real budget allocation was found for it.
                    var mismatch = c.Findings.Any(f => f.Code.Contains("cost_centre_mismatch", StringComparison.Ordinal));
                    var code = budgetAllocationAvailable && !mismatch && c.Evidence.TryGetValue("costCentre", out var cc) && Regex.IsMatch(cc, "^[A-Za-z0-9_-]{1,32}\\z") ? cc : "unmatched";
                    record["costCentre"] = code;
                }
                else if (c.Code == "PRE-02")
                {
                    AddLong(record, c, "requestedQuantity", "requestedQuantity");
                    AddLong(record, c, "onHandQuantity", "onHandQuantity");
                    AddLong(record, c, "reservedQuantity", "reservedQuantity");
                    AddLong(record, c, "availableStock", "availableStock");
                }

                records.Add(record);
            }

            var summary = new Dictionary<string, object>(common, StringComparer.Ordinal)
            {
                ["recordType"] = "summary",
                ["governanceOutcome"] = decision.Kind.ToString(),
                ["conditionCount"] = decision.Conditions.Count,
                ["failedConditionCount"] = decision.Conditions.Count(c => !c.Passed),
                ["evidenceAvailableCount"] = decision.EvidenceAvailability.Count(e => e.Available),
                ["evidenceTotalCount"] = decision.EvidenceAvailability.Count,
                ["recommendationOnly"] = true,
                ["procurementApproved"] = false,
                ["purchaseOrderCreated"] = false,
            };
            records.Add(summary);

            return Serialise(records);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or InvalidOperationException or ArgumentException or KeyNotFoundException)
        {
            return Fail("a value could not be read safely");
        }
    }

    /// <summary>Builds the single record of an evaluation error. It has no outcome, no hash and no evaluation time.</summary>
    public static AuditRecordBuildResult BuildEvaluationError(string governanceDecisionId, string? runId)
    {
        var record = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["schemaVersion"] = SchemaVersion,
            ["recordType"] = "evaluation_error",
            ["governanceDecisionId"] = governanceDecisionId,
            ["reasonCode"] = "GOV_EVALUATION_ERROR",
            ["recommendationOnly"] = true,
            ["procurementApproved"] = false,
            ["purchaseOrderCreated"] = false,
        };
        if (!string.IsNullOrWhiteSpace(runId))
        {
            record["runId"] = runId;
        }

        return Serialise(new List<Dictionary<string, object>> { record });
    }

    /// <summary>Checks one key and value against the allow-list. Returns null when fine, otherwise a short reason that never contains the value.</summary>
    public static string? CheckValue(string key, object? value)
    {
        if (!Allowed.TryGetValue(key, out var rule))
        {
            return $"key '{(key.Length > 40 ? key[..40] : key)}' is not on the allow-list";
        }

        if (value is null || value.GetType() != rule.Type)
        {
            return $"value for '{key}' has the wrong type";
        }

        switch (value)
        {
            case double d when !double.IsFinite(d):
                return $"value for '{key}' is not a finite number";
            case string s:
                if (s.Length > 1024 || (rule.Pattern is not null && !Regex.IsMatch(s, rule.Pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(200))))
                {
                    return $"value for '{key}' does not match its allowed pattern";
                }

                break;
        }

        return null;
    }

    private static void AddLong(Dictionary<string, object> record, GovernanceConditionResult condition, string evidenceKey, string recordKey)
    {
        if (!condition.Evidence.TryGetValue(evidenceKey, out var text) || text == "(missing)")
        {
            return; // missing evidence is absent, never zero
        }

        record[recordKey] = long.Parse(text, NumberStyles.Integer, CultureInfo.InvariantCulture);
    }

    private static AuditRecordBuildResult Serialise(List<Dictionary<string, object>> records)
    {
        foreach (var record in records)
        {
            foreach (var (key, value) in record)
            {
                if (CheckValue(key, value) is { } problem)
                {
                    return Fail(problem);
                }
            }
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartArray();
            foreach (var record in records)
            {
                writer.WriteStartObject();
                foreach (var (key, value) in record.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    switch (value)
                    {
                        case string s: writer.WriteString(key, s); break;
                        case int i: writer.WriteNumber(key, i); break;
                        case long l: writer.WriteNumber(key, l); break;
                        case double d: writer.WriteNumber(key, d); break;
                        case bool b: writer.WriteBoolean(key, b); break;
                    }
                }

                writer.WriteEndObject();
            }

            writer.WriteEndArray();
        }

        var json = Encoding.UTF8.GetString(stream.ToArray());
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        return new AuditRecordBuildResult(new PreparedRecordSet(json, hash, records.Count), null);
    }

    private static AuditRecordBuildResult Fail(string problem) => new(null, problem);
}
