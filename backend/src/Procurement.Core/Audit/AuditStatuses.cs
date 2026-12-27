namespace Procurement.Core.Audit;

// Phase 2 audit status model (Phase 1B R2, Section 5). These types describe the AUDIT TRAIL only.
// None of them carries a governance outcome, so audit code cannot return a different outcome (Q1).

/// <summary>Whether the decision register holds the decision.</summary>
public enum RegisterStatus
{
    /// <summary>The register row was saved (or an identical row already existed).</summary>
    Recorded,

    /// <summary>The register save failed. Nothing was saved and no ledger attempt was made.</summary>
    NotRecorded,

    /// <summary>The register save was sent but its result is not known (for example it took too long).</summary>
    Unconfirmed,
}

/// <summary>What is known about the ledger side. In Phase 2 no ledger writer exists, so the only value that is reached is <see cref="NotAttempted"/>.</summary>
public enum LedgerPersistenceStatus
{
    /// <summary>No ledger attempt was made.</summary>
    NotAttempted,

    /// <summary>An attempt started and no final result is stored yet. It is shown to callers as <see cref="Unconfirmed"/>.</summary>
    AttemptPending,

    /// <summary>All records were confirmed. Never moves back.</summary>
    Persisted,

    /// <summary>Some records were confirmed, not all.</summary>
    Partial,

    /// <summary>The attempt ended and nothing was added.</summary>
    NotPersisted,

    /// <summary>The result of the attempt is not known.</summary>
    Unconfirmed,
}

/// <summary>The approved Phase 7.2 completeness list. <see cref="Complete"/> needs a confirmed checkpoint, which does not exist yet, so Phases 2 to 4 never report it.</summary>
public enum AuditCompletenessStatus
{
    Complete,
    PersistedCheckpointPending,
    Partial,
    NotPersisted,
    Unconfirmed,
    EvaluationIncomplete,
}

/// <summary>How many ledger records the register row expects: seven for an evaluated decision, one for an evaluation error.</summary>
public enum GovernanceRecordKind
{
    Evaluated,
    EvaluationError,
}

/// <summary>Reconciliation of register and ledger. Only <see cref="NotReconciled"/> exists until a later phase.</summary>
public enum ReconciliationStatus
{
    NotReconciled,
}

/// <summary>The single list of audit reason codes (Phase 1B R2, Section 5, plus the additions marked below).</summary>
public static class AuditReasonCodes
{
    /// <summary>True only for a code defined in this class. Anything else is free text and is never stored or shown.</summary>
    public static bool IsKnown(string? code) =>
        code is not null
        && typeof(AuditReasonCodes).GetFields(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static)
            .Any(f => f.IsLiteral && f.GetRawConstantValue() is string value && string.Equals(value, code, StringComparison.Ordinal));

    public const string WriterNotConfigured = "WRT_NOT_CONFIGURED";
    public const string RegisterUnavailable = "REG_UNAVAILABLE";

    /// <summary>The register did not get its turn, or could not finish, within its own write time limit. Nothing was left half written.</summary>
    public const string RegisterWriteTimeout = "REG_WRITE_TIMEOUT";
    public const string RegisterUnconfirmed = "REG_UNCONFIRMED";

    /// <summary>Too many register writes were waiting already. This one was refused at once and nothing was saved.</summary>
    public const string RegisterBusy = "REG_QUEUE_FULL";
    public const string RecordContractInvalid = "WRT_RECORD_CONTRACT_INVALID";
    public const string Partial = "WRT_PARTIAL";
    public const string LockTimeout = "WRT_LOCK_TIMEOUT";
    public const string VerifyTimeout = "WRT_VERIFY_TIMEOUT";
    public const string AppendUnconfirmed = "WRT_APPEND_UNCONFIRMED";

    /// <summary>Named in Section 6 of the specification (same id, different content).</summary>
    public const string DecisionConflict = "REG_DECISION_CONFLICT";

    /// <summary>Phase 2 addition: the audit recorder is missing or failed before it could report. The decision itself is unaffected.</summary>
    public const string RecorderUnavailable = "AUD_RECORDER_UNAVAILABLE";

    /// <summary>Phase 2 addition: the audit time limit was used up before a ledger attempt could begin. Nothing was attempted.</summary>
    public const string AuditTimeLimit = "AUD_TIME_LIMIT";

    /// <summary>Phase 2 addition: the status update the caller asked for is not an allowed move.</summary>
    public const string StatusMoveRefused = "REG_STATUS_MOVE_REFUSED";

    /// <summary>Phase 2 addition: no register row has that decision id.</summary>
    public const string DecisionNotFound = "REG_DECISION_NOT_FOUND";

    // Phase 3: why the ledger writer refused or stopped (Phase 7.3.3, sections 7.3 and 7.4).
    public const string WriterSettingsInvalid = "WRT_SETTINGS_INVALID";
    public const string LedgerQuarantined = "WRT_QUARANTINED";
    public const string LedgerLocationMismatch = "WRT_LOCATION_MISMATCH";
    public const string LedgerAbsent = "WRT_LEDGER_ABSENT";
    public const string LedgerEmptyNotAuthorised = "WRT_LEDGER_EMPTY_NOT_AUTHORISED";
    public const string LedgerUnreadable = "WRT_LEDGER_UNREADABLE";
    public const string LedgerVerifyFailed = "WRT_VERIFY_FAILED";
    public const string DuplicateDecision = "WRT_DUPLICATE_DECISION";
    public const string LedgerDecisionConflict = "WRT_DECISION_CONFLICT";
    public const string RegisterStateForbids = "WRT_REGISTER_STATE_FORBIDS";
    public const string VerifierReportBlocks = "WRT_PROFILE_INSUFFICIENT";
    public const string WriterBusy = "WRT_QUEUE_FULL";
    public const string LedgerAppendFailed = "WRT_APPEND_FAILED";
}

/// <summary>Which status moves are allowed. <see cref="LedgerPersistenceStatus.Persisted"/> never moves back.</summary>
public static class LedgerStatusTransitions
{
    public static bool IsAllowed(LedgerPersistenceStatus from, LedgerPersistenceStatus to) => (from, to) switch
    {
        (LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending) => true,
        (LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.Persisted) => true,
        (LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.Partial) => true,
        (LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.NotPersisted) => true,
        (LedgerPersistenceStatus.AttemptPending, LedgerPersistenceStatus.Unconfirmed) => true,
        (LedgerPersistenceStatus.Unconfirmed, LedgerPersistenceStatus.AttemptPending) => true,
        (LedgerPersistenceStatus.Unconfirmed, LedgerPersistenceStatus.Persisted) => true,
        (LedgerPersistenceStatus.Unconfirmed, LedgerPersistenceStatus.Partial) => true,
        (LedgerPersistenceStatus.Unconfirmed, LedgerPersistenceStatus.NotPersisted) => true,
        (LedgerPersistenceStatus.NotPersisted, LedgerPersistenceStatus.AttemptPending) => true,
        (LedgerPersistenceStatus.Partial, LedgerPersistenceStatus.AttemptPending) => true,
        (LedgerPersistenceStatus.Partial, LedgerPersistenceStatus.Persisted) => true,
        _ => false,
    };

    /// <summary>True for a result of an attempt (not NotAttempted, not AttemptPending). The first such result is stored once as the initial status.</summary>
    public static bool IsFinalResult(LedgerPersistenceStatus status) =>
        status is LedgerPersistenceStatus.Persisted or LedgerPersistenceStatus.Partial or LedgerPersistenceStatus.NotPersisted or LedgerPersistenceStatus.Unconfirmed;
}

/// <summary>
/// What the audit side reports about one decision. It holds no governance outcome. <see cref="Completeness"/> is calculated from the other facts and
/// is never <see cref="AuditCompletenessStatus.Complete"/> in Phases 2 to 4.
/// </summary>
public sealed record GovernanceAuditStatus(
    string GovernanceDecisionId,
    RegisterStatus Register,
    LedgerPersistenceStatus Persistence,
    AuditCompletenessStatus Completeness,
    string? ReasonCode)
{
    /// <summary>Always "NotVerified" in Phase 2: no verifier has looked at anything.</summary>
    public string IntegrityStatus => "NotVerified";

    /// <summary>Always "NotCheckpointed" in Phase 2: no checkpoint exists.</summary>
    public string CheckpointStatus => "NotCheckpointed";

    /// <summary>The one place where the completeness value is calculated.</summary>
    public static AuditCompletenessStatus CalculateCompleteness(RegisterStatus register, LedgerPersistenceStatus persistence, bool evaluationFailed)
    {
        if (evaluationFailed)
        {
            return AuditCompletenessStatus.EvaluationIncomplete;
        }

        if (register == RegisterStatus.Unconfirmed)
        {
            return AuditCompletenessStatus.Unconfirmed;
        }

        return persistence switch
        {
            LedgerPersistenceStatus.Persisted => AuditCompletenessStatus.PersistedCheckpointPending,
            LedgerPersistenceStatus.Partial => AuditCompletenessStatus.Partial,
            LedgerPersistenceStatus.Unconfirmed or LedgerPersistenceStatus.AttemptPending => AuditCompletenessStatus.Unconfirmed,
            _ => AuditCompletenessStatus.NotPersisted,
        };
    }

    /// <summary>Builds a status. An attempt that is still pending is shown as Unconfirmed.</summary>
    public static GovernanceAuditStatus Create(string governanceDecisionId, RegisterStatus register, LedgerPersistenceStatus persistence, string? reasonCode, bool evaluationFailed)
    {
        var shown = persistence == LedgerPersistenceStatus.AttemptPending ? LedgerPersistenceStatus.Unconfirmed : persistence;
        return new GovernanceAuditStatus(governanceDecisionId, register, shown, CalculateCompleteness(register, shown, evaluationFailed), reasonCode);
    }
}
