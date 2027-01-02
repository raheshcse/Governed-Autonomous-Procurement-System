using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Procurement.Api.Agent;
using Procurement.Api.Conversations;
using Procurement.Api.Identity;
using Procurement.Identity;
using Procurement.Api.Orders;
using Procurement.Api.Presentation;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Controllers;

/// <summary>
/// Starts a procurement agent run. It recommends, it never creates or submits an order. Phase 10: a Requester asks, and only for cost centres in the own scope. That a person may ASK clears
/// nothing: governance checks the recommendation afterwards exactly as before, and the agent learns nothing about the person.
/// </summary>
[ApiController]
[Authorize(Policies.RequestProcurement)]
[Route("api/procurement/runs")]
public sealed class ProcurementRunsController : ControllerBase
{
    private readonly IProcurementRunService _service;
    private readonly IConversationHistoryService _history;
    private readonly ILogger<ProcurementRunsController> _logger;
    private readonly IAuthorizationService _authorization;
    private readonly CostCentreDirectory _costCentres;
    private readonly IConversationContextStore _contextStore;
    private readonly RecommendationEvidence _evidence;

    public ProcurementRunsController(IProcurementRunService service, IConversationHistoryService history, IAuthorizationService authorization, CostCentreDirectory costCentres, IConversationContextStore contextStore, RecommendationEvidence evidence, ILogger<ProcurementRunsController> logger)
    {
        _service = service;
        _history = history;
        _authorization = authorization;
        _costCentres = costCentres;
        _contextStore = contextStore;
        _evidence = evidence;
        _logger = logger;
    }

    /// <summary>The longest allowed request is about 13 KB (2,000 characters, each written as six). The server's own default of 28 MB would let anybody make it read and check far more.</summary>
    internal const int MaxRequestBytes = 64 * 1024;

    internal const string Unavailable = "The procurement assistant is temporarily unavailable. Your request has not been submitted. Please try again shortly.";

    [HttpPost]
    [EnableRateLimiting(HumanSessionSetup.AssistantLimiter)]
    [RequestSizeLimit(MaxRequestBytes)]
    [ProducesResponseType(typeof(RequesterRunView), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<RequesterRunView>> Create([FromBody] ProcurementRunRequest request, CancellationToken cancellationToken)
    {
        // The budget that is checked is the cost centre's, from the server's records. A person with exactly one cost centre does not have to name it.
        var named = string.IsNullOrWhiteSpace(request.CostCentreCode) ? null : request.CostCentreCode.Trim().ToUpperInvariant();
        var costCentre = named ?? await _costCentres.OnlyCostCentreOfAsync(User.UserId()!, cancellationToken);
        // Without a cost centre, or with one that no budget record knows, there is no budget to protect. Governance then finds no budget evidence and clears nothing, as before Phase 10.
        var departments = costCentre is null ? [] : await _costCentres.DepartmentsOfAsync(costCentre, cancellationToken);
        foreach (var department in departments)
        {
            var resource = new ProcurementResource(User.UserId(), department, costCentre, null);
            if (!(await _authorization.AuthorizeAsync(User, resource, new ProcurementRequirement(ProcurementOperation.Request))).Succeeded)
            {
                await HttpContext.RecordDeniedAsync("POST api/procurement/runs: cost centre not in scope");
                return Problem(title: "Not allowed", detail: "This cost centre is not in your scope.", statusCode: StatusCodes.Status403Forbidden, extensions: new Dictionary<string, object?> { ["code"] = "COST_CENTRE_NOT_IN_SCOPE" });
            }
        }

        if (!SampleIndustries.All.Any(i => string.Equals(i.Code, request.IndustryCode, StringComparison.OrdinalIgnoreCase)))
        {
            return Problem(title: "Unknown industry", detail: $"Unknown industry code '{request.IndustryCode}'.", statusCode: StatusCodes.Status400BadRequest);
        }

        var ownerUserId = User.UserId()!;
        var conversationId = request.ConversationId?.Trim();
        if (string.IsNullOrWhiteSpace(conversationId))
        {
            conversationId = (await _history.CreateAsync(ownerUserId, request.IndustryCode, cancellationToken)).Id;
        }

        var context = ConversationContext.Empty;
        var clientMessageId = string.IsNullOrWhiteSpace(request.ClientMessageId)
            ? Guid.NewGuid().ToString("N")
            : request.ClientMessageId.Trim();
        try
        {
            var turn = await _history.BeginAgentTurnAsync(
                ownerUserId,
                conversationId,
                clientMessageId,
                TextSanitizer.Clean(request.Message, 2000)!,
                cancellationToken);
            if (turn is null)
            {
                return NotFound();
            }

            if (turn.CompletedResponse is not null)
            {
                return Ok(await _history.PresentAsync(turn.CompletedResponse, cancellationToken));
            }

            // The quick memory of an unanswered question is lost on a restart and after an hour. The saved conversation still has it, so the answer continues the same request.
            if (turn.Unanswered is { NormalizedRequest: { } waiting } question && _contextStore.Get(conversationId, request.IndustryCode) is null)
            {
                _contextStore.Save(conversationId, question.IndustryCode, waiting);
            }

            context = await _history.ContextAsync(ownerUserId, conversationId, clientMessageId, cancellationToken);
        }
        catch (ConversationMessageConflictException)
        {
            return Problem(title: "Message conflict", detail: "This message identifier has already been used.", statusCode: StatusCodes.Status409Conflict);
        }

        var effectiveRequest = new ProcurementRunRequest
        {
            Message = request.Message,
            IndustryCode = request.IndustryCode,
            ConversationId = conversationId,
            ClientMessageId = clientMessageId,
            CostCentreCode = costCentre,
            Context = context,
        };
        _evidence.For(new OrderActor(ownerUserId, ActorType.Human, HumanRoles.Requester), departments.Count == 1 ? departments[0] : null, costCentre);
        try
        {
            var run = await RunAsync(effectiveRequest, cancellationToken);
            await RecordRequesterAsync(run.RunId);
            if (run.Proposal is not null)
            {
                run = run with { OrganisationalBudget = OrganisationalBudgetCheck.From(run.Governance, costCentre, departments.Count == 1 ? departments[0] : null, named is null) };
            }

            // From here on the answer exists. It is saved even if the browser has gone, so that sending the message again returns this answer instead of a second recommendation.
            // A recommendation and its evidence are saved together or not at all: without evidence it can be read, but not submitted.
            var response = run with { RecommendationId = await _evidence.FinishAsync(run, costCentre) };
            await _history.SaveAgentResponseAsync(ownerUserId, conversationId, clientMessageId, response, costCentre, CancellationToken.None);
            return Ok(await _history.PresentAsync(response, CancellationToken.None));
        }
        catch (UnknownIndustryException ex)
        {
            return Problem(title: "Unknown industry", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (ProcurementModelException ex)
        {
            // Log the kind and the type of the underlying error only: never the key, the prompt, or the provider's response body.
            // The reason in words is for the operator, who can do something about it. The requester only needs to know that nothing happened and that trying again is safe.
            _logger.LogWarning("Procurement run failed: {Kind} ({Cause}). {Reason}", ex.Kind, ex.InnerException?.GetType().Name ?? "none", ex.Message);
            return ex.Kind switch
            {
                ModelFailureKind.NotConfigured => Problem(title: "Procurement agent not configured", detail: Unavailable, statusCode: StatusCodes.Status503ServiceUnavailable),
                ModelFailureKind.MalformedOutput => Problem(title: "Procurement agent could not produce a result", detail: Unavailable, statusCode: StatusCodes.Status502BadGateway),
                _ => Problem(title: "Procurement agent unavailable", detail: Unavailable, statusCode: StatusCodes.Status503ServiceUnavailable),
            };
        }
    }

    /// <summary>A run that stops after governance began (the browser went away, or an error) leaves a record that says so.</summary>
    private async Task<ProcurementRunResponse> RunAsync(ProcurementRunRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return await _service.RunAsync(request, cancellationToken);
        }
        catch
        {
            await _evidence.InterruptedAsync();
            throw;
        }
    }

    /// <summary>
    /// Links the run (and with it the governance decision, which has the same run id) to the human who asked and to the AI agent that did the work, as two events with different actors.
    /// They are kept with the identity events, because the ledger's approved record has no field for either. If they cannot be saved, the answer stays as it is (Q1), and the log says so.
    /// </summary>
    private async Task RecordRequesterAsync(string runId)
    {
        try
        {
            var events = HttpContext.RequestServices.GetRequiredService<SecurityEventLog>();
            events.Add(SecurityEventTypes.ProcurementRunRequested, User.UserId(), "run " + runId); // done by the signed-in person
            await events.WriteAsync(SecurityEventTypes.AgentRunCompleted, User.UserId(), "run " + runId, SystemIdentities.ProcurementAgent); // done by the agent, for that person
        }
        catch (Exception ex)
        {
            _logger.LogError("The requester and agent of run {RunId} could not be recorded ({ErrorType}).", runId, ex.GetType().Name);
        }
    }
}
