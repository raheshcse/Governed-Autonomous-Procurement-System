using System.Numerics;

namespace AuditLedger.Format;

/// <summary>The nine approved checkpoint fields (Phase 7.2 section 13.2), unchanged. The envelope around them carries the signature.</summary>
public sealed record LedgerCheckpointRecord(string LedgerId, long Sequence, string EntryHash, DateTimeOffset CheckpointTimestamp, string? LastGovernanceDecisionId, string? PreviousCheckpointReference,
    string AuditSchemaVersion, DateTimeOffset CheckpointRecordedAt, string WriterIdentity)
{
    public Dictionary<string, object?> ToBody() => new(StringComparer.Ordinal)
    {
        ["ledgerId"] = LedgerId,
        ["sequence"] = Sequence,
        ["entryHash"] = EntryHash,
        ["checkpointTimestamp"] = Times.Text(CheckpointTimestamp),
        ["lastGovernanceDecisionId"] = LastGovernanceDecisionId,
        ["previousCheckpointReference"] = PreviousCheckpointReference,
        ["auditSchemaVersion"] = AuditSchemaVersion,
        ["checkpointRecordedAt"] = Times.Text(CheckpointRecordedAt),
        ["writerIdentity"] = WriterIdentity,
    };

    public static LedgerCheckpointRecord From(EvidenceEnvelope e) => Statement.Read(() =>
    {
        var b = Statement.Exactly(e, 9);
        return new LedgerCheckpointRecord((string)b["ledgerId"]!, Statement.Whole(b["sequence"]), (string)b["entryHash"]!, Times.Parse((string)b["checkpointTimestamp"]!), (string?)b["lastGovernanceDecisionId"],
            (string?)b["previousCheckpointReference"], (string)b["auditSchemaVersion"]!, Times.Parse((string)b["checkpointRecordedAt"]!), (string)b["writerIdentity"]!);
    });
}

/// <summary>"The signing service accepted these entries of this decision." It says nothing about whether the decision was right or approved by a person.</summary>
public sealed record AttestationRecord(string LedgerId, string GovernanceDecisionId, IReadOnlyList<(long Sequence, string EntryHash)> Entries, string? PreviousAttestationDigest, DateTimeOffset SignedAt, string AttestedIdentity)
{
    public Dictionary<string, object?> ToBody() => new(StringComparer.Ordinal)
    {
        ["ledgerId"] = LedgerId,
        ["governanceDecisionId"] = GovernanceDecisionId,
        ["entries"] = Entries.Select(object? (x) => new List<object?> { x.Sequence, x.EntryHash }).ToList(),
        ["previousAttestationDigest"] = PreviousAttestationDigest,
        ["signedAt"] = Times.Text(SignedAt),
        ["attestedIdentity"] = AttestedIdentity,
    };

    public static AttestationRecord From(EvidenceEnvelope e) => Statement.Read(() =>
    {
        var b = Statement.Exactly(e, 6);
        var entries = ((List<object?>)b["entries"]!).Select(x => ((List<object?>)x!) is { Count: 2 } p ? (Statement.Whole(p[0]), (string)p[1]!) : throw new FormatException()).ToList();
        return new AttestationRecord((string)b["ledgerId"]!, (string)b["governanceDecisionId"]!, entries, (string?)b["previousAttestationDigest"], Times.Parse((string)b["signedAt"]!), (string)b["attestedIdentity"]!);
    });
}

/// <summary>A witness of the attestation store itself: how many attestations there were and the digest of the last one.</summary>
public sealed record AttestationCheckpointRecord(string LedgerId, long Count, string? HeadDigest, string? PreviousReference, DateTimeOffset RecordedAt, string CustodianIdentity)
{
    public Dictionary<string, object?> ToBody() => new(StringComparer.Ordinal)
    {
        ["ledgerId"] = LedgerId, ["count"] = Count, ["headDigest"] = HeadDigest, ["previousReference"] = PreviousReference, ["recordedAt"] = Times.Text(RecordedAt), ["custodianIdentity"] = CustodianIdentity,
    };

    public static AttestationCheckpointRecord From(EvidenceEnvelope e) => Statement.Read(() =>
    {
        var b = Statement.Exactly(e, 6);
        return new AttestationCheckpointRecord((string)b["ledgerId"]!, Statement.Whole(b["count"]), (string?)b["headDigest"], (string?)b["previousReference"], Times.Parse((string)b["recordedAt"]!), (string)b["custodianIdentity"]!);
    });
}

/// <summary>What a person may decide about an incident.</summary>
public static class ReviewAction
{
    public const string Acknowledge = "ACKNOWLEDGE";
    public const string AuthoriseRecovery = "AUTHORISE_RECOVERY";
    public const string RejectRecovery = "REJECT_RECOVERY";
    public const string Close = "CLOSE";

    public static bool IsKnown(string s) => s is Acknowledge or AuthoriseRecovery or RejectRecovery or Close;
}

/// <summary>One human decision about one incident. It is bound to the exact evidence the person saw: if the evidence changes, the decision no longer fits.</summary>
public sealed record IncidentReviewRecord(string LedgerId, string IncidentId, string Action, string EvidenceDigest, string Reviewer, string ReasonCode, string? SuccessorLedgerId, DateTimeOffset DecidedAt)
{
    public Dictionary<string, object?> ToBody() => new(StringComparer.Ordinal)
    {
        ["ledgerId"] = LedgerId, ["incidentId"] = IncidentId, ["action"] = Action, ["evidenceDigest"] = EvidenceDigest, ["reviewer"] = Reviewer, ["reasonCode"] = ReasonCode,
        ["successorLedgerId"] = SuccessorLedgerId, ["decidedAt"] = Times.Text(DecidedAt),
    };

    public static IncidentReviewRecord From(EvidenceEnvelope e) => Statement.Read(() =>
    {
        var b = Statement.Exactly(e, 8);
        return new IncidentReviewRecord((string)b["ledgerId"]!, (string)b["incidentId"]!, (string)b["action"]!, (string)b["evidenceDigest"]!, (string)b["reviewer"]!, (string)b["reasonCode"]!,
            (string?)b["successorLedgerId"], Times.Parse((string)b["decidedAt"]!));
    });
}

internal static class Statement
{
    public static IReadOnlyDictionary<string, object?> Exactly(EvidenceEnvelope e, int keys) => e.Body.Count == keys ? e.Body : throw new StrictFormatException("SIG_METADATA_INVALID");

    public static long Whole(object? v) => v is long l ? l : (long)(BigInteger)v!;

    public static T Read<T>(Func<T> read)
    {
        try
        {
            return read();
        }
        catch (Exception ex) when (ex is InvalidCastException or KeyNotFoundException or FormatException or NullReferenceException or OverflowException or ArgumentException)
        {
            throw new StrictFormatException("SIG_METADATA_INVALID");
        }
    }
}
