using System.Diagnostics;
using Procurement.Core.Audit;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;

namespace Procurement.Api.GovernanceAudit;

/// <summary>What the recorder is given after governance has finished. <see cref="Decision"/> is null when the evaluation itself failed.</summary>
public sealed record GovernanceAuditInput(string GovernanceDecisionId, string? RunId, GovernanceDecision? Decision);

/// <summary>
/// Records the audit trail of one governance decision. It NEVER throws, returns only an audit status (which carries no governance outcome), and is called
/// AFTER governance has decided, outside the gate's evaluation try block, so nothing here can turn Allowed or Denied into Error (Q1).
/// </summary>
public interface IGovernanceAuditRecorder
{
    Task<GovernanceAuditStatus> RecordAsync(GovernanceAuditInput input);
}

/// <summary>
/// The recorder (Phase 2; a ledger writer is optional since Phase 3): build the allow-listed template, save the register row (before any ledger attempt, AD-04), and, only if a ledger writer is registered,
/// make ONE bounded attempt. With no writer (the default) it stops after the register save and reports <c>WRT_NOT_CONFIGURED</c>.
///
/// Safety rules: constructors do no work; dependencies are looked up inside the try block; the caller's cancellation token is NOT used (a caller who
/// disconnects after the decision still gets a row); one total time limit covers register and ledger; an uncertain outcome is reported as Unconfirmed
/// and is never retried inside the request. Only the decision id and the exception TYPE are logged.
/// </summary>
public sealed class GovernanceAuditRecorder : IGovernanceAuditRecorder
{
    private sealed record Dependencies(
        IGovernanceDecisionRegister Register,
        GovernanceAuditOptions Options,
        GovernancePolicyOptions PolicyOptions,
        Func<IAuditLedgerWriter?> Writer,
        TimeProvider Time,
        ILogger Logger);

    private readonly Func<Dependencies> _resolve;
    private readonly Func<IAuditProblemSink?> _problems;

    /// <summary>Normal use: dependencies are resolved lazily, inside <see cref="RecordAsync"/>'s try block, so a bad setting can never break the gate's construction.</summary>
    public GovernanceAuditRecorder(IServiceProvider services)
    {
        _problems = () => (IAuditProblemSink?)services.GetService(typeof(IAuditProblemSink));
        _resolve = () => new Dependencies(
            (IGovernanceDecisionRegister?)services.GetService(typeof(IGovernanceDecisionRegister)) ?? throw new InvalidOperationException("No decision register is registered."),
            (GovernanceAuditOptions?)services.GetService(typeof(GovernanceAuditOptions)) ?? new GovernanceAuditOptions(),
            (GovernancePolicyOptions?)services.GetService(typeof(GovernancePolicyOptions)) ?? throw new InvalidOperationException("No policy options are registered."),
            () => (IAuditLedgerWriter?)services.GetService(typeof(IAuditLedgerWriter)),
            (TimeProvider?)services.GetService(typeof(TimeProvider)) ?? TimeProvider.System,
            (ILogger?)((ILoggerFactory?)services.GetService(typeof(ILoggerFactory)))?.CreateLogger<GovernanceAuditRecorder>() ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    /// <summary>For tests and explicit wiring.</summary>
    public GovernanceAuditRecorder(
        IGovernanceDecisionRegister register,
        GovernanceAuditOptions options,
        GovernancePolicyOptions policyOptions,
        IAuditLedgerWriter? writer = null,
        TimeProvider? time = null,
        ILogger<GovernanceAuditRecorder>? logger = null,
        IAuditProblemSink? problems = null)
    {
        _problems = () => problems;
        _resolve = () => new Dependencies(register, options, policyOptions, () => writer, time ?? TimeProvider.System,
            (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance);
    }

    public async Task<GovernanceAuditStatus> RecordAsync(GovernanceAuditInput input)
    {
        var status = await RecordCoreAsync(input).ConfigureAwait(false);
        ReportProblem(status, input?.Decision is null);
        return status;
    }

    /// <summary>
    /// Phase 7: tells the incident sink, if there is one, about anything that did not go as it should. It runs after the status is final and is not awaited, so it can change
    /// neither the status nor the governance result, and a broken sink is ignored.
    /// </summary>
    private void ReportProblem(GovernanceAuditStatus status, bool evaluationFailed)
    {
        try
        {
            if (_problems() is not { } sink)
            {
                return;
            }

            var now = TimeProvider.System.GetUtcNow();
            if (evaluationFailed)
            {
                sink.Report(new AuditProblem("GOV_EVALUATION_ERROR", "governance-evaluation", status.GovernanceDecisionId, now));
            }

            var sound = status.Register == RegisterStatus.Recorded
                && (status.Persistence == LedgerPersistenceStatus.Persisted || (status.Persistence == LedgerPersistenceStatus.NotAttempted && status.ReasonCode == AuditReasonCodes.WriterNotConfigured));
            if (!sound)
            {
                sink.Report(new AuditProblem(status.ReasonCode ?? AuditReasonCodes.RecorderUnavailable, status.Register == RegisterStatus.Recorded ? "ledger-writer" : "decision-register", status.GovernanceDecisionId, now));
            }
        }
        catch
        {
            // Reporting a problem must never become one.
        }
    }

    private async Task<GovernanceAuditStatus> RecordCoreAsync(GovernanceAuditInput input)
    {
        var decisionId = input?.GovernanceDecisionId ?? "unknown";
        var evaluationFailed = input?.Decision is null;
        var register = RegisterStatus.NotRecorded;
        var persistence = LedgerPersistenceStatus.NotAttempted;
        string? reason = AuditReasonCodes.RecorderUnavailable;
        ILogger? logger = null;
        try
        {
            ArgumentNullException.ThrowIfNull(input);
            var deps = _resolve();
            logger = deps.Logger;
            var clock = Stopwatch.StartNew();
            var total = deps.Options.TotalLimit > TimeSpan.Zero ? Min(deps.Options.TotalLimit, MaxTotalLimit) : TimeSpan.FromSeconds(2);

            // 1. Build the template. A failure here is reported, not thrown, and the decision is still registered (without a template).
            AuditRecordBuildResult build;
            string? configurationHash = null;
            if (input.Decision is null)
            {
                try
                {
                    build = AuditRecordBuilder.BuildEvaluationError(input.GovernanceDecisionId, input.RunId);
                }
                catch (Exception ex)
                {
                    deps.Logger.LogError("Audit records for decision {DecisionId} could not be prepared ({ErrorType}).", decisionId, ex.GetType().Name);
                    build = new AuditRecordBuildResult(null, "preparation failed");
                }
            }
            else
            {
                try
                {
                    configurationHash = GovernancePolicyConfigurationHasher.Compute(deps.PolicyOptions);
                    build = AuditRecordBuilder.Build(input.GovernanceDecisionId, input.Decision, configurationHash);
                }
                catch (Exception ex)
                {
                    deps.Logger.LogError("Audit records for decision {DecisionId} could not be prepared ({ErrorType}).", decisionId, ex.GetType().Name);
                    build = new AuditRecordBuildResult(null, "preparation failed");
                }
            }

            if (!build.Succeeded)
            {
                deps.Logger.LogWarning("Audit records for decision {DecisionId} could not be built safely ({Problem}).", decisionId, build.Problem);
            }

            // 2. Save the register row BEFORE any ledger attempt.
            // The register columns are checked with the same value rules as the template. A value that fails is not stored (null), and the template is then not trusted either.
            var now = deps.Time.GetUtcNow();
            var d = input.Decision;
            if (AuditRecordBuilder.CheckValue("governanceDecisionId", input.GovernanceDecisionId) is not null)
            {
                deps.Logger.LogError("The governance decision id is not in the allowed form, so nothing was registered.");
                return Finish(RegisterStatus.NotRecorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RecordContractInvalid);
            }

            var columnsValid = true;
            string? Checked(string key, string? value)
            {
                if (value is null)
                {
                    return null;
                }

                if (AuditRecordBuilder.CheckValue(key, value) is not null)
                {
                    columnsValid = false;
                    return null;
                }

                return value;
            }

            var runIdColumn = Checked("runId", string.IsNullOrWhiteSpace(input.RunId) ? null : input.RunId);
            var specNameColumn = Checked("specificationName", d?.SpecificationName);
            var specVersionColumn = Checked("specificationVersion", d?.SpecificationVersion);
            var outcomeColumn = Checked("governanceOutcome", d?.Kind.ToString());
            if (!columnsValid && build.Succeeded)
            {
                build = new AuditRecordBuildResult(null, "register column value not allowed");
            }
            var row = new GovernanceDecisionRecord
            {
                GovernanceDecisionId = input.GovernanceDecisionId,
                RunId = runIdColumn,
                RecordKind = d is null ? GovernanceRecordKind.EvaluationError : GovernanceRecordKind.Evaluated,
                GovernanceOutcome = outcomeColumn,
                SealedProposalHash = d is not null && ProposalHasher.IsWellFormed(d.SealedProposalHash) ? d.SealedProposalHash : null,
                EvaluatedAt = d?.EvaluatedAt.ToUniversalTime(),
                RecordedAt = now,
                SpecificationName = specNameColumn,
                SpecificationVersion = specVersionColumn,
                PolicyConfigurationHash = configurationHash,
                LatestPersistenceStatus = LedgerPersistenceStatus.NotAttempted,
                LastUpdatedAt = now,
                PreparedRecords = build.Records?.Json,
                PreparedRecordsHash = build.Records?.Hash,
            };

            var registerLimit = Min(deps.Options.RegisterLimit > TimeSpan.Zero ? deps.Options.RegisterLimit : total, total);
            var saved = await WaitAsync(deps.Register.RecordAsync(row, CancellationToken.None), registerLimit).ConfigureAwait(false);
            if (!saved.Completed)
            {
                deps.Logger.LogError("The audit register did not answer in time for decision {DecisionId}. Its result is not known.", decisionId);
                return Finish(RegisterStatus.Unconfirmed, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RegisterUnconfirmed);
            }

            if (saved.Value is null || !saved.Value.IsSuccess)
            {
                deps.Logger.LogError("The audit register did not save decision {DecisionId} ({Reason}). No ledger attempt was made.", decisionId, saved.Value?.ReasonCode ?? AuditReasonCodes.RegisterUnavailable);
                return Finish(RegisterStatus.NotRecorded, LedgerPersistenceStatus.NotAttempted, saved.Value?.ReasonCode ?? AuditReasonCodes.RegisterUnavailable);
            }

            register = RegisterStatus.Recorded;
            if (build.Records is not null)
            {
                // The spec asks for the template hash in the application log too, so a later change of both the template and its hash in the register can be noticed.
                deps.Logger.LogInformation("Audit template hash {TemplateHash} was registered for decision {DecisionId}.", build.Records.Hash, decisionId);
            }

            if (!build.Succeeded)
            {
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RecordContractInvalid);
            }

            // 3. Without a ledger writer (the default) this is the end. With one, make exactly one bounded attempt.
            // It is looked up only now, after the row is saved, so a writer that cannot be built never costs the register row.
            IAuditLedgerWriter? writer;
            try
            {
                writer = deps.Writer();
            }
            catch (Exception ex)
            {
                deps.Logger.LogError("The ledger writer could not be set up for decision {DecisionId} ({ErrorType}).", decisionId, ex.GetType().Name);
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.WriterSettingsInvalid);
            }

            if (writer is null)
            {
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.WriterNotConfigured);
            }

            var remaining = total - clock.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.AuditTimeLimit);
            }

            var pending = await WaitAsync(deps.Register.UpdateStatusAsync(input.GovernanceDecisionId, LedgerPersistenceStatus.NotAttempted, LedgerPersistenceStatus.AttemptPending, null, CancellationToken.None), remaining).ConfigureAwait(false);
            if (!pending.Completed)
            {
                // The update is still queued or running. It may yet move the row to AttemptPending, so "NotAttempted" would be too sure. The writer is not called.
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.RegisterUnconfirmed);
            }

            if (pending.Value is null || !pending.Value.IsSuccess)
            {
                // The register answered "no". The writer was not called, so nothing was attempted.
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RegisterUnavailable);
            }

            persistence = LedgerPersistenceStatus.AttemptPending;
            if (RegisteredDecision.From(pending.Value) is not { } registered)
            {
                // The register said yes but did not show a stored row that is marked as an attempt. Without that proof nothing may be written (AD-04).
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.RegisterUnconfirmed);
            }

            Task<LedgerWriteResult> writerTask;
            try
            {
                writerTask = writer.WriteAsync(registered);
            }
            catch (Exception ex)
            {
                deps.Logger.LogError("The ledger writer failed to start for decision {DecisionId} ({ErrorType}).", decisionId, ex.GetType().Name);
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed);
            }

            WaitResult<LedgerWriteResult> written;
            try
            {
                written = await WaitAsync(writerTask, Max(total - clock.Elapsed, TimeSpan.Zero)).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                deps.Logger.LogError("The ledger writer failed for decision {DecisionId} ({ErrorType}). The outcome is not known.", decisionId, ex.GetType().Name);
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed);
            }

            if (!written.Completed)
            {
                // The attempt may still finish. Its real result is saved when it does, but this response does not wait for it.
                _ = SaveLateResultAsync(deps, input.GovernanceDecisionId, writerTask, build.Records?.RecordCount ?? 0);
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed);
            }

            var result = written.Value!;
            var expectedRecords = build.Records?.RecordCount ?? 0;
            var final = Normalise(result.Status, result.ConfirmedRecords, expectedRecords);
            var finalReason = SafeReason(result.ReasonCode, final);
            var stored = await WaitAsync(deps.Register.UpdateStatusAsync(input.GovernanceDecisionId, LedgerPersistenceStatus.AttemptPending, final, finalReason, CancellationToken.None), Max(total - clock.Elapsed, TimeSpan.FromMilliseconds(250))).ConfigureAwait(false);
            if (!stored.Completed || stored.Value is null || !stored.Value.IsSuccess)
            {
                // The ledger result is known but could not be saved. The row stays AttemptPending, so the response says Unconfirmed.
                return Finish(RegisterStatus.Recorded, LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.RegisterUnconfirmed);
            }

            return Finish(RegisterStatus.Recorded, final, final == LedgerPersistenceStatus.Persisted ? null : finalReason);
        }
        catch (Exception ex)
        {
            // The recorder never throws. Report what is known so far.
            try
            {
                logger?.LogError("The governance audit recorder failed for decision {DecisionId} ({ErrorType}). The governance result is unchanged.", decisionId, ex.GetType().Name);
            }
            catch
            {
                // Logging must not throw either.
            }

            return Finish(register, persistence == LedgerPersistenceStatus.AttemptPending ? LedgerPersistenceStatus.Unconfirmed : persistence, reason);
        }

        GovernanceAuditStatus Finish(RegisterStatus r, LedgerPersistenceStatus p, string? code) =>
            GovernanceAuditStatus.Create(decisionId, r, p, code, evaluationFailed);
    }

    private static LedgerPersistenceStatus Normalise(LedgerPersistenceStatus status, int confirmed, int expected)
    {
        var known = status switch
        {
            LedgerPersistenceStatus.Persisted or LedgerPersistenceStatus.Partial or LedgerPersistenceStatus.NotPersisted => status,
            _ => LedgerPersistenceStatus.Unconfirmed, // anything unclear is Unconfirmed
        };

        // A writer's own words are not enough: "Persisted" needs every expected record confirmed, and "Partial" needs at least one but not all.
        return known switch
        {
            LedgerPersistenceStatus.Persisted when expected <= 0 || confirmed != expected => confirmed > 0 && confirmed < expected ? LedgerPersistenceStatus.Partial : LedgerPersistenceStatus.Unconfirmed,
            LedgerPersistenceStatus.Partial when confirmed <= 0 || confirmed >= expected => LedgerPersistenceStatus.Unconfirmed,
            _ => known,
        };
    }

    /// <summary>Only a code from our own list is stored or shown. Free text from a writer never reaches the register or the response.</summary>
    private static string? SafeReason(string? code, LedgerPersistenceStatus status)
    {
        if (status == LedgerPersistenceStatus.Persisted)
        {
            return null;
        }

        return code is not null && AuditReasonCodes.IsKnown(code) ? code : AuditReasonCodes.AppendUnconfirmed;
    }

    private static async Task SaveLateResultAsync(Dependencies deps, string decisionId, Task<LedgerWriteResult> writerTask, int expectedRecords)
    {
        try
        {
            var result = await writerTask.ConfigureAwait(false);
            await deps.Register.UpdateStatusAsync(decisionId, LedgerPersistenceStatus.AttemptPending, Normalise(result.Status, result.ConfirmedRecords, expectedRecords), SafeReason(result.ReasonCode, Normalise(result.Status, result.ConfirmedRecords, expectedRecords)), CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try
            {
                deps.Logger.LogError("The late ledger result for decision {DecisionId} could not be saved ({ErrorType}).", decisionId, ex.GetType().Name);
            }
            catch
            {
                // Nothing more can be done.
            }
        }
    }

    /// <summary>The audit step can never be set to hold a request longer than this, whatever the configuration says.</summary>
    internal static readonly TimeSpan MaxTotalLimit = TimeSpan.FromSeconds(10);

    private readonly record struct WaitResult<T>(bool Completed, T? Value);

    private static async Task<WaitResult<T>> WaitAsync<T>(Task<T> task, TimeSpan limit)
    {
        if (task.IsCompletedSuccessfully)
        {
            return new WaitResult<T>(true, task.Result); // already finished: never report "not completed" for a result we have
        }

        if (limit > TimeSpan.Zero)
        {
            using var cts = new CancellationTokenSource();
            var delay = Task.Delay(limit, cts.Token);
            var done = await Task.WhenAny(task, delay).ConfigureAwait(false);
            if (done == task)
            {
                await cts.CancelAsync().ConfigureAwait(false);
                return new WaitResult<T>(true, await task.ConfigureAwait(false));
            }
        }

        // Late or never: make sure a later failure is observed and not raised on a finalizer thread.
        _ = task.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        return new WaitResult<T>(false, default);
    }

    private static TimeSpan Min(TimeSpan a, TimeSpan b) => a < b ? a : b;

    private static TimeSpan Max(TimeSpan a, TimeSpan b) => a > b ? a : b;
}
