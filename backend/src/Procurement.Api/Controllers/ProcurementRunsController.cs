using Microsoft.AspNetCore.Mvc;
using Procurement.Api.Agent;

namespace Procurement.Api.Controllers;

/// <summary>Starts a procurement agent run. Phase 5 only: it recommends, it never creates or submits an order.</summary>
[ApiController]
[Route("api/procurement/runs")]
public sealed class ProcurementRunsController : ControllerBase
{
    private readonly IProcurementRunService _service;
    private readonly ILogger<ProcurementRunsController> _logger;

    public ProcurementRunsController(IProcurementRunService service, ILogger<ProcurementRunsController> logger)
    {
        _service = service;
        _logger = logger;
    }

    [HttpPost]
    [ProducesResponseType(typeof(ProcurementRunResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status502BadGateway)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    public async Task<ActionResult<ProcurementRunResponse>> Create([FromBody] ProcurementRunRequest request, CancellationToken cancellationToken)
    {
        try
        {
            return Ok(await _service.RunAsync(request, cancellationToken));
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
}
