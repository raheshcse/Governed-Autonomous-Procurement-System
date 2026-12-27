using System.Numerics;
using System.Text.RegularExpressions;

namespace AuditLedger.Format;

/// <summary>
/// The approved shape of a governance audit record: which roles exist, which keys may appear, and what every value may look like. The writer checks it before an append and
/// the verifier checks it again from the file. It is a second, separate copy of the rules in the API's record builder on purpose; a test proves the two agree.
/// </summary>
public static class AuditContract
{
    public const string Summary = "SUMMARY";
    public const string EvaluationError = "EVALUATION_ERROR";

    /// <summary>The approved evaluation order. Locked.</summary>
    public static IReadOnlyList<string> Conditions { get; } = ["INV-03", "INV-01", "INV-02", "INV-04", "PRE-01", "PRE-02"];

    private enum Kind
    {
        Whole,
        Real,
        Flag,
        Text,
    }

    private const string Id = @"^[A-Za-z0-9._:-]{1,64}\z";
    private const string Name = @"^[A-Za-z0-9._:/ -]{1,128}\z";
    private const string Hash = @"^[0-9a-f]{64}\z";

    private static readonly Dictionary<string, (Kind Kind, string? Pattern)> Template = new(StringComparer.Ordinal)
    {
        ["schemaVersion"] = (Kind.Whole, null),
        ["recordType"] = (Kind.Text, @"^(condition|summary|evaluation_error)\z"),
        ["governanceDecisionId"] = (Kind.Text, Id),
        ["runId"] = (Kind.Text, Id),
        ["sealedProposalHash"] = (Kind.Text, Hash),
        ["specificationName"] = (Kind.Text, Name),
        ["specificationVersion"] = (Kind.Text, Name),
        ["policyConfigurationHash"] = (Kind.Text, Hash),
        ["evaluatedAt"] = (Kind.Text, @"^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}(\.[0-9]{1,7})?Z\z"),
        ["conditionCode"] = (Kind.Text, @"^(INV|PRE)-[0-9]{2}\z"),
        ["conditionOrder"] = (Kind.Whole, null),
        ["conditionKind"] = (Kind.Text, @"^(Invariant|Precondition)\z"),
        ["outcome"] = (Kind.Text, @"^(Allowed|Denied|InsufficientEvidence)\z"),
        ["passed"] = (Kind.Flag, null),
        ["findingCodes"] = (Kind.Text, @"^[a-z0-9_.,]{0,512}\z"),
        ["gammaHat"] = (Kind.Real, null),
        ["requiredGammaHat"] = (Kind.Real, null),
        ["terminalState"] = (Kind.Text, @"^[A-Za-z0-9_.-]{1,64}\z"),
        ["costCentre"] = (Kind.Text, @"^[A-Za-z0-9_-]{1,32}\z"),
        ["proposedCostCents"] = (Kind.Whole, null),
        ["allocatedCents"] = (Kind.Whole, null),
        ["committedCents"] = (Kind.Whole, null),
        ["remainingBudgetCents"] = (Kind.Whole, null),
        ["requestedQuantity"] = (Kind.Whole, null),
        ["onHandQuantity"] = (Kind.Whole, null),
        ["reservedQuantity"] = (Kind.Whole, null),
        ["availableStock"] = (Kind.Whole, null),
        ["governanceOutcome"] = (Kind.Text, @"^(Allowed|Denied|TerminalState)\z"),
        ["conditionCount"] = (Kind.Whole, null),
        ["failedConditionCount"] = (Kind.Whole, null),
        ["evidenceAvailableCount"] = (Kind.Whole, null),
        ["evidenceTotalCount"] = (Kind.Whole, null),
        ["recommendationOnly"] = (Kind.Flag, null),
        ["procurementApproved"] = (Kind.Flag, null),
        ["purchaseOrderCreated"] = (Kind.Flag, null),
        ["reasonCode"] = (Kind.Text, @"^[A-Z0-9_]{1,64}\z"),
    };

    /// <summary>Known only when the ledger is written, so never part of the stored template.</summary>
    private static readonly Dictionary<string, (Kind Kind, string? Pattern)> WriteTime = new(StringComparer.Ordinal)
    {
        ["conditionsExpected"] = (Kind.Whole, null),
        ["conditionsRecorded"] = (Kind.Whole, null),
        ["recordedLate"] = (Kind.Flag, null),
        ["delayReasonCode"] = (Kind.Text, @"^(LEDGER_UNAVAILABLE|WRITE_TIMEOUT|OUTCOME_UNCONFIRMED_RESOLVED|REGISTER_RECOVERY)\z"),
        ["entryId_INV01"] = (Kind.Text, Id),
        ["entryId_INV02"] = (Kind.Text, Id),
        ["entryId_INV03"] = (Kind.Text, Id),
        ["entryId_INV04"] = (Kind.Text, Id),
        ["entryId_PRE01"] = (Kind.Text, Id),
        ["entryId_PRE02"] = (Kind.Text, Id),
    };

    public static IReadOnlyCollection<string> TemplateKeys => Template.Keys;

    public static IReadOnlyCollection<string> WriteTimeKeys => WriteTime.Keys;

    public static string EntryReferenceKey(string conditionCode) => "entryId_" + conditionCode.Replace("-", string.Empty, StringComparison.Ordinal);

    /// <summary>The roles a decision must have: seven for an evaluated decision, one for an evaluation error.</summary>
    public static IReadOnlyList<string> ExpectedRoles(bool evaluationError) => evaluationError ? [EvaluationError] : [.. Conditions, Summary];

    /// <summary>The role of a payload, or null when it is not an audit record.</summary>
    public static string? RoleOf(IReadOnlyDictionary<string, object?> payload) => payload.GetValueOrDefault("recordType") switch
    {
        "condition" => payload.GetValueOrDefault("conditionCode") is string c && Conditions.Contains(c) ? c : null,
        "summary" => Summary,
        "evaluation_error" => EvaluationError,
        _ => null,
    };

    /// <summary>Checks one payload. Returns null when it follows the contract, otherwise the name of the first key that does not (never its value).</summary>
    public static string? FirstViolation(IReadOnlyDictionary<string, object?> payload)
    {
        foreach (var (key, value) in payload)
        {
            if (!Template.TryGetValue(key, out var rule) && !WriteTime.TryGetValue(key, out rule))
            {
                return "unknown key";
            }

            var ok = rule.Kind switch
            {
                Kind.Whole => value is int or long || (value is BigInteger b && b >= long.MinValue && b <= long.MaxValue),
                Kind.Real => value is double d && double.IsFinite(d),
                Kind.Flag => value is bool,
                _ => value is string s && s.Length <= 1024 && Regex.IsMatch(s, rule.Pattern!, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(500)),
            };
            if (!ok)
            {
                return key;
            }
        }

        var role = RoleOf(payload);
        string[] required = role switch
        {
            null => ["recordType"],
            Summary => ["schemaVersion", "governanceDecisionId", "evaluatedAt", "governanceOutcome", "conditionCount", "failedConditionCount", "recommendationOnly", "procurementApproved", "purchaseOrderCreated"],
            EvaluationError => ["schemaVersion", "governanceDecisionId", "reasonCode", "recommendationOnly", "procurementApproved", "purchaseOrderCreated"],
            _ => ["schemaVersion", "governanceDecisionId", "evaluatedAt", "conditionOrder", "conditionKind", "outcome", "passed"],
        };
        if (role is null)
        {
            return "recordType";
        }

        return required.FirstOrDefault(k => !payload.ContainsKey(k));
    }

    /// <summary>
    /// Reads the stored template (a JSON array) into payloads with exact types. A whole gamma such as 2 is turned back into the double 2.0 it was, because the ledger hashes
    /// 2 and 2.0 differently. Throws <see cref="StrictFormatException"/> when anything is not as approved.
    /// </summary>
    public static IReadOnlyList<Dictionary<string, object?>> ReadTemplate(string json, string governanceDecisionId, bool evaluationError)
    {
        if (StrictJson.Parse(System.Text.Encoding.UTF8.GetBytes(json)) is not List<object?> list)
        {
            throw new StrictFormatException("REC_TEMPLATE_INVALID");
        }

        var result = new List<Dictionary<string, object?>>();
        foreach (var item in list)
        {
            if (item is not Dictionary<string, object?> payload)
            {
                throw new StrictFormatException("REC_TEMPLATE_INVALID");
            }

            foreach (var key in payload.Keys.ToList())
            {
                payload[key] = payload[key] switch
                {
                    BigInteger b when Template.TryGetValue(key, out var rule) && rule.Kind == Kind.Real => (double)b,
                    BigInteger b when b >= long.MinValue && b <= long.MaxValue => (long)b,
                    var other => other,
                };
            }

            if (FirstViolation(payload) is not null || payload.Keys.Any(WriteTime.ContainsKey) || !Equals(payload["governanceDecisionId"], governanceDecisionId))
            {
                throw new StrictFormatException("REC_TEMPLATE_INVALID");
            }

            result.Add(payload);
        }

        if (!result.Select(RoleOf).SequenceEqual(ExpectedRoles(evaluationError)))
        {
            throw new StrictFormatException("REC_TEMPLATE_INVALID");
        }

        return result;
    }
}
