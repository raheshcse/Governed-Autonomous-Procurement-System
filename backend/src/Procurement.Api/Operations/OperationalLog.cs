using Procurement.Api.Agent;
using Procurement.Api.GovernanceAudit;
using Procurement.Core.Audit;

namespace Procurement.Api.Operations;

/// <summary>
/// The structured events that operators and alerts use. Each has a fixed event id and fixed field names, and carries identifiers, codes, counts and times only: never the user's request,
/// a product, supplier or cost centre, an amount, a file path or an exception text. To get one JSON object per line, set <c>Logging:Console:FormatterName</c> to <c>json</c>.
/// </summary>
internal static partial class OperationalLog
{
    [LoggerMessage(EventId = 9001, EventName = "GovernanceDecision", Level = LogLevel.Information,
        Message = "Governance decision {DecisionId} for run {RunId}: {Outcome}, not passed: {FailedConditions}. Register {RegisterStatus}, ledger {PersistenceStatus}, reason {ReasonCode}. {ElapsedMs} ms.")]
    private static partial void Decided(ILogger logger, string decisionId, string runId, string outcome, string failedConditions, RegisterStatus registerStatus, LedgerPersistenceStatus persistenceStatus, string reasonCode, long elapsedMs);

    [LoggerMessage(EventId = 9002, EventName = "AuditTrailProblem", Level = LogLevel.Warning,
        Message = "The audit trail of decision {DecisionId} is not complete: register {RegisterStatus}, ledger {PersistenceStatus}, reason {ReasonCode}. The governance result is unchanged.")]
    private static partial void AuditProblem(ILogger logger, string decisionId, RegisterStatus registerStatus, LedgerPersistenceStatus persistenceStatus, string reasonCode);

    [LoggerMessage(EventId = 9003, EventName = "TerminalState", Level = LogLevel.Critical, Message = "Decision {DecisionId} for run {RunId} reported a Terminal State. People must look at it.")]
    private static partial void Terminal(ILogger logger, string decisionId, string runId);

    [LoggerMessage(EventId = 9010, EventName = "ProductionSettingsProblem", Level = LogLevel.Warning, Message = "This process runs as Production, but these settings are not suitable for it: {Codes}. See the deployment procedures.")]
    internal static partial void ProductionSettings(ILogger logger, string codes);

    internal static void Decision(ILogger logger, string runId, ProposalGovernanceSummary summary, GovernanceAuditSummary audit, TimeSpan elapsed) => Safely(() => Write(logger, runId, summary, audit, elapsed));

    private static void Write(ILogger logger, string runId, ProposalGovernanceSummary summary, GovernanceAuditSummary audit, TimeSpan elapsed)
    {
        // Each event on its own: a log that fails for one must not swallow the next. The most important one comes first.
        var reason = audit.ReasonCode ?? "NONE";
        if (summary.Decision == nameof(Procurement.Governance.Models.GovernanceDecisionKind.TerminalState))
        {
            Safely(() => Terminal(logger, audit.GovernanceDecisionId, runId));
        }

        if (audit.RegisterStatus != RegisterStatus.Recorded || (audit.PersistenceStatus != LedgerPersistenceStatus.Persisted && reason != AuditReasonCodes.WriterNotConfigured))
        {
            Safely(() => AuditProblem(logger, audit.GovernanceDecisionId, audit.RegisterStatus, audit.PersistenceStatus, reason));
        }

        var failed = string.Join(',', summary.Conditions.Where(c => !c.Passed).Select(c => c.Code));
        Safely(() => Decided(logger, audit.GovernanceDecisionId, runId, summary.Decision, failed.Length == 0 ? "none" : failed, audit.RegisterStatus, audit.PersistenceStatus, reason, (long)elapsed.TotalMilliseconds));
    }

    private static void Safely(Action write)
    {
        try
        {
            write();
        }
        catch
        {
            // Logging must never change a governance result.
        }
    }
}
