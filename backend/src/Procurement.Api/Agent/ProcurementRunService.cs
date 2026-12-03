using Microsoft.Agents.AI.Workflows;
using Procurement.Api.Catalogue;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Agent;

public sealed class UnknownIndustryException : Exception
{
    public UnknownIndustryException(string code) : base($"Unknown industry code '{code}'.") { }
}

public interface IProcurementRunService
{
    Task<ProcurementRunResponse> RunAsync(ProcurementRunRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Runs one procurement workflow. It reads the catalogue only through <see cref="ICatalogueQueries"/> (via the toolbox),
/// keeps state in memory, and never creates an order. A failed run is thrown as <see cref="ProcurementModelException"/>
/// so the API can return a clear error instead of a fake answer.
/// </summary>
public sealed class ProcurementRunService : IProcurementRunService
{
    private const string WorkflowFailedMessage = "The procurement workflow failed unexpectedly. Please try again.";

    private readonly ICatalogueQueries _queries;
    private readonly IProcurementModel _model;
    private readonly ProcurementAgentOptions _options;
    private readonly IConversationContextStore _store;
    private readonly ILogger _logger;

    public ProcurementRunService(
        ICatalogueQueries queries,
        IProcurementModel model,
        ProcurementAgentOptions options,
        IConversationContextStore store,
        ILogger<ProcurementRunService>? logger = null)
    {
        _logger = (ILogger?)logger ?? Microsoft.Extensions.Logging.Abstractions.NullLogger.Instance;
        _queries = queries;
        _model = model;
        _options = options;
        _store = store;
    }

    public async Task<ProcurementRunResponse> RunAsync(ProcurementRunRequest request, CancellationToken cancellationToken)
    {
        var industry = SampleIndustries.All.FirstOrDefault(i => string.Equals(i.Code, request.IndustryCode, StringComparison.OrdinalIgnoreCase))
            ?? throw new UnknownIndustryException(request.IndustryCode);

        if (_model.ConfigurationProblem is { } problem)
        {
            throw new ProcurementModelException(ModelFailureKind.NotConfigured, problem);
        }

        var message = TextSanitizer.Clean(request.Message, 2000)
            ?? throw new ArgumentException("The message is empty.", nameof(request));
        var conversationId = string.IsNullOrWhiteSpace(request.ConversationId) ? Guid.NewGuid().ToString("N") : request.ConversationId.Trim();
        var previous = _store.Get(conversationId, industry.Code);

        var toolbox = new CatalogueToolbox(_queries, industry, _options.MaxToolCalls);
        var state = new ProcurementRunState(Guid.NewGuid().ToString("N"), conversationId, message, industry, previous, toolbox);

        var finished = await ExecuteAsync(state, cancellationToken);

        if (finished.Status == RunStatus.Failed)
        {
            throw new ProcurementModelException(finished.FailureKind ?? ModelFailureKind.ProviderUnavailable, finished.FailureMessage ?? "The procurement run failed.");
        }

        if (finished.Status == RunStatus.ClarificationNeeded && finished.Request is not null)
        {
            _store.Save(conversationId, industry.Code, finished.Request);
        }
        else
        {
            _store.Remove(conversationId);
        }

        return ToResponse(finished);
    }

    private async Task<ProcurementRunState> ExecuteAsync(ProcurementRunState state, CancellationToken cancellationToken)
    {
        var workflow = ProcurementWorkflowFactory.Build(_model, _options);
        ProcurementRunState? result = null;
        try
        {
            var run = await InProcessExecution.RunAsync(workflow, state, cancellationToken: cancellationToken);
            foreach (var evt in run.NewEvents)
            {
                switch (evt)
                {
                    case ExecutorFailedEvent failed:
                        throw WorkflowFailure(state, $"executor '{failed.ExecutorId}' failed", failed.Data);
                    case WorkflowErrorEvent error:
                        throw WorkflowFailure(state, "workflow error", error.Exception);
                    case WorkflowOutputEvent output when output.As<ProcurementRunState>() is { } final:
                        result = final;
                        break;
                }
            }
        }
        catch (ProcurementModelException)
        {
            throw;
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            throw WorkflowFailure(state, "unexpected exception", ex);
        }

        return result ?? throw new ProcurementModelException(ModelFailureKind.ProviderUnavailable, "The procurement workflow ended without a result.");
    }

    /// <summary>
    /// Builds the exception for a failed workflow. The user-facing message is generic and safe. The real cause is kept as the
    /// inner exception and written to the server log (never returned by the API), so failures can be diagnosed in development.
    /// </summary>
    private ProcurementModelException WorkflowFailure(ProcurementRunState state, string what, Exception? cause)
    {
        _logger.LogError(cause, "Procurement run {RunId} failed: {What}", state.RunId, what);
        return new ProcurementModelException(ModelFailureKind.ProviderUnavailable, WorkflowFailedMessage, cause);
    }

    private static ProcurementRunResponse ToResponse(ProcurementRunState s)
    {
        var warnings = new List<string>(s.Warnings);
        if (s.Request is not null && s.Status is RunStatus.ProposalReady or RunStatus.NoEligibleCandidates)
        {
            warnings.AddRange(MissingInformationDetector.OptionalGaps(s.Request));
        }

        return new ProcurementRunResponse(
            s.RunId,
            s.ConversationId,
            s.Status,
            s.UserMessage ?? string.Empty,
            s.Message,
            s.Industry.Code,
            s.Industry.DisplayName,
            s.Request,
            s.Missing,
            s.Plan,
            s.Proposal,
            s.Offers.Where(o => !o.PassedValidation).ToList(),
            s.Assumptions.Distinct().ToList(),
            warnings.Distinct().ToList(),
            PurchaseOrderCreated: false,
            RunNotices.NoOrder);
    }
}
