namespace Procurement.Incidents;

/// <summary>The six failure classes of Phase 7.3.5 section 15.2, plus one for a code nobody has classified yet, which is handled as strictly as the worst class.</summary>
public enum FailureClass
{
    GovernanceEvaluation,
    AuditPersistence,
    LedgerIntegrity,
    WriterAuthenticity,
    CheckpointIntegrity,
    Infrastructure,
    Unclassified,
}

public enum IncidentSeverity
{
    Medium,
    High,
}

/// <summary>What one class needs before an incident may end.</summary>
public sealed record IncidentPolicy(FailureClass Class, IncidentSeverity Severity)
{
    /// <summary>Broken or contradicted evidence needs two different people. Everything else needs one.</summary>
    public int ApprovalsNeeded => Severity == IncidentSeverity.High ? 2 : 1;

    /// <summary>A verifier report made after the recovery decision is needed whenever recorded evidence could be affected.</summary>
    public bool NeedsVerifierReport => Class is not (FailureClass.GovernanceEvaluation or FailureClass.Infrastructure);

    public static IncidentPolicy For(string code)
    {
        FailureClass c;
        if (code is "GOV_EVALUATION_ERROR")
        {
            c = FailureClass.GovernanceEvaluation;
        }
        else if (code.EndsWith("_UNAVAILABLE", StringComparison.Ordinal) || code.StartsWith("REG_", StringComparison.Ordinal) && code != "REG_DECISION_CONFLICT" || code.StartsWith("AUD_", StringComparison.Ordinal)
                 || code is "WRT_LOCK_TIMEOUT" or "WRT_VERIFY_TIMEOUT" or "WRT_QUEUE_FULL" or "WRT_LEDGER_UNREADABLE" or "WRT_SETTINGS_INVALID" or "LEDGER_OPEN_DENIED" or "LEDGER_SNAPSHOT_UNSTABLE" or "LEDGER_TOO_LARGE" or "CKPT_NONE_SUPPLIED" or "KEY_TRUST_STALE"
                     or "REC_RECONCILIATION_FAILED" or "LEDGER_EMPTY_UNCONFIRMED" or "INC_EVIDENCE_LINE_TORN")
        {
            c = FailureClass.Infrastructure;
        }
        else if (code is "WRT_VERIFY_FAILED" or "WRT_LEDGER_ABSENT" or "WRT_LEDGER_EMPTY_NOT_AUTHORISED" or "WRT_LOCATION_MISMATCH" or "WRT_PROFILE_INSUFFICIENT"
                 || code.StartsWith("FMT_", StringComparison.Ordinal) || code.StartsWith("CHAIN_", StringComparison.Ordinal) || code.StartsWith("LEDGER_", StringComparison.Ordinal))
        {
            c = FailureClass.LedgerIntegrity;
        }
        else if (code.StartsWith("SIG_", StringComparison.Ordinal) || code.StartsWith("ATT_", StringComparison.Ordinal) || code.StartsWith("KEY_", StringComparison.Ordinal))
        {
            c = FailureClass.WriterAuthenticity;
        }
        else if (code.StartsWith("CKPT_", StringComparison.Ordinal))
        {
            c = FailureClass.CheckpointIntegrity;
        }
        else if (code.StartsWith("WRT_", StringComparison.Ordinal) || code.StartsWith("REC_", StringComparison.Ordinal) || code == "REG_DECISION_CONFLICT")
        {
            c = FailureClass.AuditPersistence;
        }
        else
        {
            c = FailureClass.Unclassified;
        }

        var high = c is FailureClass.LedgerIntegrity or FailureClass.WriterAuthenticity or FailureClass.CheckpointIntegrity or FailureClass.Unclassified
            || code is "WRT_QUARANTINED" or "WRT_DUPLICATE_DECISION" or "WRT_DECISION_CONFLICT" or "REG_DECISION_CONFLICT" or "REC_UNREGISTERED_ENTRY" or "REC_UNEXPECTED_ENTRY" or "REC_DUPLICATE_ROLE" or "REC_DUPLICATE_REGISTER_ID"
                or "REC_OUTCOME_INCONSISTENT" or "REC_FIELD_DISAGREEMENT" or "REC_PAYLOAD_CONTRACT_VIOLATION";
        return new IncidentPolicy(c, high ? IncidentSeverity.High : IncidentSeverity.Medium);
    }
}
