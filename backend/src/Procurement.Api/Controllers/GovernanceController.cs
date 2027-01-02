using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Procurement.Api.Orders;
using Procurement.Identity;

namespace Procurement.Api.Controllers;

/// <summary>The Governance Centre, read only. An Administrator gets the rules and the numbers; an Auditor also gets the latest checks of orders in scope.</summary>
[ApiController]
[Route("api/governance")]
[Authorize(Policies.ViewGovernance)]
public sealed class GovernanceController(GovernanceCentreService governance) : ControllerBase
{
    [HttpGet]
    public Task<GovernanceCentreView> Get(CancellationToken cancellationToken) => governance.BuildAsync(User, cancellationToken);
}
