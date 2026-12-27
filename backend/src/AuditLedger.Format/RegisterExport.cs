using System.Numerics;

namespace AuditLedger.Format;

/// <summary>One decision as the register knew it when it was exported. The verifier reads this file and never the database.</summary>
public sealed record ExportedDecision(string GovernanceDecisionId, string? RunId, bool EvaluationError, string? GovernanceOutcome, string? SealedProposalHash, DateTimeOffset? EvaluatedAt, DateTimeOffset RecordedAt,
    string PersistenceStatus, string? ConfirmedCheckpointReference);

public sealed record RegisterExport(DateTimeOffset ExportedAt, IReadOnlyList<ExportedDecision> Decisions)
{
    private static readonly string[] Keys = ["confirmedCheckpointReference", "evaluatedAt", "evaluationError", "governanceDecisionId", "governanceOutcome", "persistenceStatus", "recordedAt", "runId", "sealedProposalHash"];

    public string ToJson() => CanonicalJson.Text(new Dictionary<string, object?>
    {
        ["exportVersion"] = 1L,
        ["exportedAt"] = Times.Text(ExportedAt),
        ["count"] = (long)Decisions.Count,
        ["decisions"] = Decisions.Select(object? (d) => new Dictionary<string, object?>
        {
            ["governanceDecisionId"] = d.GovernanceDecisionId,
            ["runId"] = d.RunId,
            ["evaluationError"] = d.EvaluationError,
            ["governanceOutcome"] = d.GovernanceOutcome,
            ["sealedProposalHash"] = d.SealedProposalHash,
            ["evaluatedAt"] = d.EvaluatedAt is { } e ? Times.Text(e) : null,
            ["recordedAt"] = Times.Text(d.RecordedAt),
            ["persistenceStatus"] = d.PersistenceStatus,
            ["confirmedCheckpointReference"] = d.ConfirmedCheckpointReference,
        }).ToList(),
    });

    public static RegisterExport Parse(byte[] bytes)
    {
        try
        {
            var map = StrictJson.ParseObject(bytes);
            var decisions = ((List<object?>)map["decisions"]!).Select(item =>
            {
                var d = (Dictionary<string, object?>)item!;
                if (d.Count != Keys.Length || Keys.Any(k => !d.ContainsKey(k)))
                {
                    throw new StrictFormatException("REC_REGISTER_UNAVAILABLE");
                }

                return new ExportedDecision((string)d["governanceDecisionId"]!, (string?)d["runId"], (bool)d["evaluationError"]!, (string?)d["governanceOutcome"], (string?)d["sealedProposalHash"],
                    d["evaluatedAt"] is string e ? Times.Parse(e) : null, Times.Parse((string)d["recordedAt"]!), (string)d["persistenceStatus"]!, (string?)d["confirmedCheckpointReference"]);
            }).ToList();
            if ((BigInteger)map["count"]! != decisions.Count || (BigInteger)map["exportVersion"]! != 1)
            {
                throw new StrictFormatException("REC_REGISTER_UNAVAILABLE");
            }

            if (decisions.Any(d => string.IsNullOrEmpty(d.GovernanceDecisionId) || string.IsNullOrEmpty(d.PersistenceStatus)))
            {
                throw new StrictFormatException("REC_REGISTER_UNAVAILABLE");
            }

            return new RegisterExport(Times.Parse((string)map["exportedAt"]!), decisions);
        }
        catch (Exception ex) when (ex is InvalidCastException or KeyNotFoundException or FormatException or NullReferenceException or ArgumentException or OverflowException)
        {
            throw new StrictFormatException("REC_REGISTER_UNAVAILABLE");
        }
    }
}
