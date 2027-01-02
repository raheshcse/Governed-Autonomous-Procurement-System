using System.Text.Json.Serialization;
using Procurement.Api.GovernanceAudit;
using Procurement.Api.Operations;
using Procurement.Governance.Models;
using Procurement.Governance.Specifications;

namespace Procurement.Api.Agent;

/// <summary>What the API shows about governance for a recommendation. It is a sanitized view: no evidence values, no exception text.</summary>
public sealed record ProposalGovernanceSummary(
    bool Evaluated,
    string Decision,
    bool Cleared,
    bool ProcurementApproved,
    IReadOnlyList<GovernanceConditionSummary> Conditions,
    string Notice,
    GovernanceAuditSummary? Audit = null);

/// <summary>One of the six conditions, with its public result and the policy's own finding messages.</summary>
/// <summary>The two Gamma values are for the order evidence; the run response does not carry them.</summary>
public sealed record GovernanceConditionSummary(
    string Code, bool Passed, string Outcome, IReadOnlyList<string> Findings,
    [property: JsonIgnore] double? Gamma = null, [property: JsonIgnore] double? RequiredGamma = null);

/// <summary>Reads the governance state of a proposal. The application calls it; the agent never does.</summary>
public interface IProposalGovernanceGate
{
    Task<ProposalGovernanceSummary> EvaluateAsync(ProcurementRunState run, CancellationToken cancellationToken);

    /// <summary>
    /// The same checks for a proposal that the order workflow built from a stored order (submission, approval, execution). Each call is a new, separately recorded
    /// evaluation. An implementation that does not offer it answers "not cleared".
    /// </summary>
    Task<ProposalGovernanceSummary> EvaluateProposalAsync(GovernanceProposal proposal, CancellationToken cancellationToken) =>
        Task.FromResult(ProposalGovernanceGate.NotEvaluated("Error"));
}

/// <summary>
/// The single application path from an agent proposal to governance (Phase 6.5):
/// agent proposal (already validated and priced by the backend) -> <see cref="GovernanceProposal"/> -> <see cref="ProcurementGovernanceService"/>
/// (seals the proposal, collects evidence, runs the six VSL gates) -> <see cref="GovernanceDecision"/> -> sanitized summary.
///
/// Rules: a Denied decision never clears the proposal. An Allowed decision only says "governance has no objection": it never approves, orders or pays
/// (<see cref="ProposalGovernanceSummary.ProcurementApproved"/> is always false). Any exception other than cancellation fails closed.
/// Every value in the governance proposal comes from the validated catalogue offer, never from free model text.
/// </summary>
public sealed class ProposalGovernanceGate : IProposalGovernanceGate
{
    internal const string EvaluatedNotice = "Governance checked this recommendation. A clear result does not approve or order anything; no purchase order was created.";
    internal const string NotClearedNotice = "Governance did not clear this recommendation. No purchase order was created.";

    private readonly ProcurementGovernanceService _governance;
    private readonly ILogger _logger;
    private readonly IGovernanceAuditRecorder? _recorder;

    public ProposalGovernanceGate(ProcurementGovernanceService governance, ILogger<ProposalGovernanceGate>? logger = null, IGovernanceAuditRecorder? recorder = null)
    {
        ArgumentNullException.ThrowIfNull(governance);
        _governance = governance;
        _logger = (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _recorder = recorder;
    }

    /// <summary>The summary used when governance did not run or failed: never cleared.</summary>
    public static ProposalGovernanceSummary NotEvaluated(string decision = "NotEvaluated") =>
        new(false, decision, false, false, Array.Empty<GovernanceConditionSummary>(), NotClearedNotice);

    public async Task<ProposalGovernanceSummary> EvaluateAsync(ProcurementRunState run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        var governanceProposal = Map(run);
        return governanceProposal is null ? NotEvaluated() : await EvaluateProposalAsync(governanceProposal, cancellationToken).ConfigureAwait(false);
    }

    public async Task<ProposalGovernanceSummary> EvaluateProposalAsync(GovernanceProposal proposal, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(proposal);

        // One id per evaluation (D2). It is created before evaluation so every outcome, including an error, can be recorded under it.
        var decisionId = Guid.NewGuid().ToString("D");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        GovernanceDecision? decision = null;
        ProposalGovernanceSummary summary;
        try
        {
            decision = await _governance.EvaluateAsync(proposal, cancellationToken).ConfigureAwait(false);
            summary = Summarize(decision);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            // Fail closed: log the cause on the server, return only a generic "not cleared".
            _logger.LogError("Governance evaluation failed for run {RunId} ({ErrorType}); the recommendation is not cleared.", proposal.RunId, ex.GetType().Name); // the text could hold a path or data
            summary = NotEvaluated("Error");
        }

        // The audit step is OUTSIDE the evaluation try block above on purpose (Q1): nothing it does can turn Allowed or Denied into Error.
        // It reports beside the decision, never inside it, and the summary above is returned unchanged apart from the added audit object.
        var audit = await RecordAuditAsync(decisionId, proposal.RunId, decision).ConfigureAwait(false);
        OperationalLog.Decision(_logger, proposal.RunId ?? string.Empty, summary, audit, clock.Elapsed);
        return summary with { Audit = audit };
    }

    private async Task<GovernanceAuditSummary> RecordAuditAsync(string decisionId, string? runId, GovernanceDecision? decision)
    {
        var evaluationFailed = decision is null;
        try
        {
            if (_recorder is null)
            {
                return GovernanceAuditSummary.NotRecorded(decisionId, Procurement.Core.Audit.AuditReasonCodes.RecorderUnavailable, evaluationFailed);
            }

            var status = await _recorder.RecordAsync(new GovernanceAuditInput(decisionId, runId, decision)).ConfigureAwait(false);
            return GovernanceAuditSummary.From(status, evaluationFailed);
        }
        catch (Exception ex)
        {
            // The recorder is written never to throw. This is the second line of defence. Even a failing logger must not change the governance result.
            try
            {
                _logger.LogError("The governance audit step failed for decision {DecisionId} ({ErrorType}). The governance result is unchanged.", decisionId, ex.GetType().Name);
            }
            catch
            {
                // Logging must not throw either.
            }
            return GovernanceAuditSummary.NotRecorded(decisionId, Procurement.Core.Audit.AuditReasonCodes.RecorderUnavailable, evaluationFailed);
        }
    }

    /// <summary>Builds the governance proposal from the validated recommended offer. Returns null when there is nothing to govern.</summary>
    internal static GovernanceProposal? Map(ProcurementRunState run) => run.Proposal?.Recommended is { } offer ? Map(run, offer) : null;

    /// <summary>The proposal that this product would be. A refused product gives one too, so that governance can say which rule is in the way.</summary>
    internal static GovernanceProposal Map(ProcurementRunState run, ProposalOffer offer) => new(
            RunId: run.RunId,
            ConversationId: run.ConversationId,
            OriginalRequest: run.Message,
            ItemDescription: run.Request?.ItemDescription,
            IndustryCode: run.Industry.Code,
            CategoryName: offer.CategoryName,
            CostCentreCode: string.IsNullOrWhiteSpace(run.CostCentreCode) ? null : run.CostCentreCode.Trim(),
            ProductId: offer.ProductId,
            Sku: offer.Sku,
            ProductName: offer.ProductName,
            SupplierId: offer.SupplierId,
            SupplierName: offer.SupplierName,
            UnitOfMeasure: offer.UnitOfMeasure,
            Quantity: offer.RequestedQuantity,
            UnitPriceCents: offer.UnitPriceCents,
            Currency: offer.Currency,
            TotalCents: offer.TotalCents);

    private static double? Finite(double? value) => value is { } v && double.IsFinite(v) ? v : null;

    internal static ProposalGovernanceSummary Summarize(GovernanceDecision decision)
    {
        var conditions = decision.Conditions
            .Select(c => new GovernanceConditionSummary(c.Code, c.Passed, c.Outcome.ToString(), c.Findings.Select(f => f.Message).ToArray(), Finite(c.GammaHat), Finite(c.RequiredGammaHat)))
            .ToArray();
        var cleared = decision.Kind == GovernanceDecisionKind.Allowed;
        return new ProposalGovernanceSummary(true, decision.Kind.ToString(), cleared, ProcurementApproved: false, conditions, cleared ? EvaluatedNotice : NotClearedNotice);
    }
}
