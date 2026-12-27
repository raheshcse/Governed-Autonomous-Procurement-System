namespace Procurement.Core.Audit;

/// <summary>
/// One row of the governance decision register (Phase 1B R2, Section 4). It holds identifiers, outcomes, hashes, times and statuses only.
/// It never holds request text, names, finding messages, exception text or evidence source text (data minimisation).
/// </summary>
public sealed class GovernanceDecisionRecord
{
    /// <summary>Internal key. Set by the register.</summary>
    public long Id { get; init; }

    /// <summary>One per evaluation. Unique. Also the duplicate check.</summary>
    public required string GovernanceDecisionId { get; init; }

    /// <summary>As supplied by the run. Never invented.</summary>
    public string? RunId { get; init; }

    public required GovernanceRecordKind RecordKind { get; init; }

    /// <summary>Allowed, Denied or TerminalState. Null for an evaluation error.</summary>
    public string? GovernanceOutcome { get; init; }

    public string? SealedProposalHash { get; init; }

    /// <summary>The authoritative evaluation time. Null only for an evaluation error.</summary>
    public DateTimeOffset? EvaluatedAt { get; init; }

    /// <summary>When this row was saved. Never used as the evaluation time.</summary>
    public required DateTimeOffset RecordedAt { get; init; }

    public string? SpecificationName { get; init; }

    public string? SpecificationVersion { get; init; }

    public string? PolicyConfigurationHash { get; init; }

    /// <summary>The first final ledger result. Null until there is one, then never changed.</summary>
    public LedgerPersistenceStatus? InitialPersistenceStatus { get; init; }

    public LedgerPersistenceStatus LatestPersistenceStatus { get; init; } = LedgerPersistenceStatus.NotAttempted;

    public string? LastReasonCode { get; init; }

    public DateTimeOffset LastUpdatedAt { get; init; }

    public int AttemptCount { get; init; }

    public ReconciliationStatus ReconciliationStatus { get; init; } = ReconciliationStatus.NotReconciled;

    /// <summary>Always empty until a later phase creates checkpoints.</summary>
    public string? ConfirmedCheckpointReference { get; init; }

    /// <summary>A template of the allow-listed ledger records (JSON text). Null when the records could not be built safely.</summary>
    public string? PreparedRecords { get; init; }

    public string? PreparedRecordsHash { get; init; }

    /// <summary>True if every fixed column equals the other row's. Row id, save time and status columns are left out.</summary>
    public bool HasSameContentAs(GovernanceDecisionRecord other) =>
        string.Equals(GovernanceDecisionId, other.GovernanceDecisionId, StringComparison.Ordinal)
        && string.Equals(RunId, other.RunId, StringComparison.Ordinal)
        && RecordKind == other.RecordKind
        && string.Equals(GovernanceOutcome, other.GovernanceOutcome, StringComparison.Ordinal)
        && string.Equals(SealedProposalHash, other.SealedProposalHash, StringComparison.Ordinal)
        && EvaluatedAt == other.EvaluatedAt
        && string.Equals(SpecificationName, other.SpecificationName, StringComparison.Ordinal)
        && string.Equals(SpecificationVersion, other.SpecificationVersion, StringComparison.Ordinal)
        && string.Equals(PolicyConfigurationHash, other.PolicyConfigurationHash, StringComparison.Ordinal)
        && string.Equals(PreparedRecordsHash, other.PreparedRecordsHash, StringComparison.Ordinal);
}

public enum RegisterOutcome
{
    /// <summary>The row was saved, or the status was updated.</summary>
    Saved,

    /// <summary>The same id with the same content already existed. The existing row is returned and nothing was written.</summary>
    Duplicate,

    /// <summary>The same id with different content. Refused.</summary>
    Conflict,

    /// <summary>The database could not be used. Nothing was saved.</summary>
    Unavailable,

    /// <summary>A status update named an id that does not exist.</summary>
    NotFound,

    /// <summary>A status update was refused: not an allowed move, or the stored status was not the expected one.</summary>
    StatusRefused,
}

/// <summary>What a register call returns. The write methods never throw for a storage failure (the read method FindAsync may, and has no Phase 2 caller).</summary>
public sealed record RegisterResult(RegisterOutcome Outcome, GovernanceDecisionRecord? Record, string? ReasonCode)
{
    public bool IsSuccess => Outcome is RegisterOutcome.Saved or RegisterOutcome.Duplicate;
}

/// <summary>The application-side decision register (AD-04). Written BEFORE any ledger attempt.</summary>
public interface IGovernanceDecisionRegister
{
    Task<RegisterResult> RecordAsync(GovernanceDecisionRecord record, CancellationToken cancellationToken);

    /// <summary>Moves the ledger status from <paramref name="expected"/> to <paramref name="next"/> in one step. Refused if the stored status differs or the move is not allowed.</summary>
    Task<RegisterResult> UpdateStatusAsync(string governanceDecisionId, LedgerPersistenceStatus expected, LedgerPersistenceStatus next, string? reasonCode, CancellationToken cancellationToken);

    Task<GovernanceDecisionRecord?> FindAsync(string governanceDecisionId, CancellationToken cancellationToken);
}

/// <summary>What a ledger writer reports for one decision.</summary>
public sealed record LedgerWriteResult(LedgerPersistenceStatus Status, string? ReasonCode, int ConfirmedRecords);

/// <summary>
/// Proof that a decision was saved in the register before any ledger attempt (AD-04). The only way to get one is a successful register answer whose stored row is already
/// marked as an attempt in progress. The ledger writer also reads the row again itself, so this type is a guard against mistakes, not the only check.
/// </summary>
public sealed class RegisteredDecision
{
    private RegisteredDecision(GovernanceDecisionRecord record) => Record = record;

    public GovernanceDecisionRecord Record { get; }

    /// <summary>Null when the register did not confirm a stored row in the "attempt pending" state.</summary>
    public static RegisteredDecision? From(RegisterResult? result) =>
        result is { IsSuccess: true, Record: { LatestPersistenceStatus: LedgerPersistenceStatus.AttemptPending, AttemptCount: > 0 } record } ? new RegisteredDecision(record) : null;
}

/// <summary>
/// Writes the records of one registered decision to the audit ledger. The contract follows the Phase 1B specification, section 6 (D-SEAM, reconciled in Phase 3): it takes a
/// <see cref="RegisteredDecision"/> and no cancellation token, because an append that has begun cannot be cancelled. The caller limits how long it WAITS, not the write.
/// </summary>
public interface IAuditLedgerWriter
{
    Task<LedgerWriteResult> WriteAsync(RegisteredDecision decision);
}

/// <summary>Reading and housekeeping of the register for operator tools. Kept apart from <see cref="IGovernanceDecisionRegister"/> so the request path cannot use it.</summary>
public interface IGovernanceRegisterMaintenance
{
    /// <summary>Every row, oldest first.</summary>
    Task<IReadOnlyList<GovernanceDecisionRecord>> ListAsync(CancellationToken cancellationToken);

    /// <summary>Stores the reference of a checkpoint that the verifier has confirmed. Only for a persisted decision, and only once: a stored reference never changes.</summary>
    Task<RegisterResult> ConfirmCheckpointAsync(string governanceDecisionId, string checkpointReference, CancellationToken cancellationToken);
}

/// <summary>One audit problem seen while a decision was recorded. Codes and ids only: no text from the request, no governance outcome.</summary>
public sealed record AuditProblem(string Code, string Component, string GovernanceDecisionId, DateTimeOffset SeenAt);

/// <summary>
/// Where the recorder reports audit problems (Phase 7). Implementations must never throw and must answer quickly. Reporting a problem changes neither the governance result
/// nor the audit status.
/// </summary>
public interface IAuditProblemSink
{
    void Report(AuditProblem problem);
}
