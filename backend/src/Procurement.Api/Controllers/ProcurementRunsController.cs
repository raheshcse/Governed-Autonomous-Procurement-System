using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Procurement.Api.Agent;
using Procurement.Api.Identity;
using Procurement.Identity;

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
    private readonly ILogger<ProcurementRunsController> _logger;
    private readonly IAuthorizationService _authorization;
    private readonly CostCentreDirectory _costCentres;

    public ProcurementRunsController(IProcurementRunService service, IAuthorizationService authorization, CostCentreDirectory costCentres, ILogger<ProcurementRunsController> logger)
    {
        _service = service;
        _authorization = authorization;
        _costCentres = costCentres;
        _logger = logger;
    }

    /// <summary>The longest allowed request is about 13 KB (2,000 characters, each written as six). The server's own default of 28 MB would let anybody make it read and check far more.</summary>
    internal const int MaxRequestBytes = 64 * 1024;

    [HttpPost]
    [EnableRateLimiting(HumanSessionSetup.AssistantLimiter)]
    [RequestSizeLimit(MaxRequestBytes)]
    [ProducesResponseType(typeof(ProcurementRunResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ProcurementRunResponse>> Create([FromBody] ProcurementRunRequest request, CancellationToken cancellationToken)
    {
        // Without a cost centre, or with one that no budget record knows, there is no budget to protect. Governance then finds no budget evidence and clears nothing, as before Phase 10.
        foreach (var department in string.IsNullOrWhiteSpace(request.CostCentreCode) ? [] : await _costCentres.DepartmentsOfAsync(request.CostCentreCode, cancellationToken))
        {
            var resource = new ProcurementResource(User.UserId(), department, request.CostCentreCode, null);
            if (!(await _authorization.AuthorizeAsync(User, resource, new ProcurementRequirement(ProcurementOperation.Request))).Succeeded)
            {
                await HttpContext.RecordDeniedAsync("POST api/procurement/runs: cost centre not in scope");
                return Problem(title: "Not allowed", detail: "This cost centre is not in your scope.", statusCode: StatusCodes.Status403Forbidden, extensions: new Dictionary<string, object?> { ["code"] = "COST_CENTRE_NOT_IN_SCOPE" });
            }
        }

        try
        {
            var run = await _service.RunAsync(request, cancellationToken);
            await RecordRequesterAsync(run.RunId);
            return Ok(run);
        }
        catch (UnknownIndustryException ex)
        {
            return Problem(title: "Unknown industry", detail: ex.Message, statusCode: StatusCodes.Status400BadRequest);
        }
        catch (ProcurementModelException ex)
        {
            // Log the kind and the type of the underlying error only: never the key, the prompt, or the provider's response body.
            _logger.LogWarning("Procurement run failed: {Kind} ({Cause})", ex.Kind, ex.InnerException?.GetType().Name ?? "none");
            return ex.Kind switch
            {
                ModelFailureKind.NotConfigured => Problem(title: "Procurement agent not configured", detail: ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable),
                ModelFailureKind.MalformedOutput => Problem(title: "Procurement agent could not produce a result", detail: ex.Message, statusCode: StatusCodes.Status502BadGateway),
                _ => Problem(title: "Procurement agent unavailable", detail: ex.Message, statusCode: StatusCodes.Status503ServiceUnavailable),
            };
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
