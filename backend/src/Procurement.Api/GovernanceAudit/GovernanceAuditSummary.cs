using Procurement.Core.Audit;

namespace Procurement.Api.GovernanceAudit;

/// <summary>
/// The additive "audit" object inside the "governance" object of a run response. It reports the audit trail beside the governance result and never inside it:
/// it holds no governance outcome, and nothing in it can change one. Statuses are separate facts and are never merged into one word.
/// </summary>
public sealed record GovernanceAuditSummary(
    string GovernanceDecisionId,
    RegisterStatus RegisterStatus,
    LedgerPersistenceStatus PersistenceStatus,
    string IntegrityStatus,
    string CheckpointStatus,
    AuditCompletenessStatus CompletenessStatus,
    string? ReasonCode,
    string Notice)
{
    internal const string NotVerified = "NotVerified";
    internal const string NotCheckpointed = "NotCheckpointed";

    public static GovernanceAuditSummary From(GovernanceAuditStatus status, bool evaluationFailed = false)
    {
        ArgumentNullException.ThrowIfNull(status);
        return new GovernanceAuditSummary(
            status.GovernanceDecisionId, status.Register, status.Persistence, NotVerified, NotCheckpointed, status.Completeness, status.ReasonCode,
            NoticeFor(status, evaluationFailed));
    }

    /// <summary>The summary used when no recorder is set up. The decision was not recorded, and the response says so.</summary>
    public static GovernanceAuditSummary NotRecorded(string governanceDecisionId, string reasonCode, bool evaluationFailed) =>
        From(GovernanceAuditStatus.Create(governanceDecisionId, RegisterStatus.NotRecorded, LedgerPersistenceStatus.NotAttempted, reasonCode, evaluationFailed), evaluationFailed);

    private static string NoticeFor(GovernanceAuditStatus s, bool evaluationFailed)
    {
        var prefix = evaluationFailed ? "Governance could not be evaluated, so there is no governance result to record. " : string.Empty;
        var body = s.Register switch
        {
            RegisterStatus.NotRecorded => "The audit register could not save this decision. The governance result is unchanged. No ledger record was written.",
            RegisterStatus.Unconfirmed => "It is not known whether the audit register saved this decision. The governance result is unchanged.",
            _ => s.Persistence switch
            {
                LedgerPersistenceStatus.Persisted => "The decision was saved in the audit register and all ledger records were confirmed. They are not yet verified or checkpointed.",
                LedgerPersistenceStatus.Partial => "The decision was saved in the audit register. Only some ledger records were confirmed.",
                LedgerPersistenceStatus.Unconfirmed => "The decision was saved in the audit register. It is not known whether the ledger records were written.",
                LedgerPersistenceStatus.NotPersisted => "The decision was saved in the audit register. No ledger record was written.",
                _ => s.ReasonCode == AuditReasonCodes.WriterNotConfigured
                    ? "The decision was saved in the audit register. No ledger record was written because no ledger writer is set up. This audit trail does not approve or order anything."
                    : "The decision was saved in the audit register. No ledger record was written. This audit trail does not approve or order anything.",
            },
        };
        return prefix + body;
    }
}
