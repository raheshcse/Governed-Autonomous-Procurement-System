using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Procurement.Api.Orders;
using Procurement.Identity;

namespace Procurement.Api.Controllers;

/// <summary>Verified, read-only ledger events of orders and of requests for a recommendation, for Auditors. There is no way to change, repair or delete anything here.</summary>
[ApiController]
[Route("api/audit/ledger-events")]
[Authorize(Policies.ReadLedgerEvents)]
public sealed class LedgerEventsController(OrderQueries queries, LedgerInvestigationService investigation) : ControllerBase
{
    /// <summary>One page of events, newest first unless asked otherwise. Page on with <paramref name="before"/> (newest first) or <paramref name="after"/> (oldest first).</summary>
    /// <param name="orderNumber">An order number, which also finds the request that the order came from, or the reference of a request ("REQ-" and at least eight characters).</param>
    [HttpGet]
    public async Task<LedgerEventsPageView> List(
        [FromQuery, Range(1, 100)] int take = 50,
        [FromQuery, Range(0, int.MaxValue)] int? before = null,
        [FromQuery, Range(0, int.MaxValue)] int? after = null,
        [FromQuery, RegularExpression("^(newest|oldest)$")] string sort = "newest",
        [FromQuery, MaxLength(40)] string? orderNumber = null,
        [FromQuery, MaxLength(64)] string? eventType = null,
        [FromQuery, MaxLength(40)] string? actor = null,
        [FromQuery, MaxLength(40)] string? outcome = null,
        [FromQuery, RegularExpression("^(Verified|Altered|Unconfirmed)$")] string? evidence = null,
        [FromQuery] DateTimeOffset? from = null,
        [FromQuery] DateTimeOffset? to = null,
        CancellationToken cancellationToken = default)
    {
        var scope = await queries.AuditorScopeAsync(User, cancellationToken);
        var filter = new LedgerEventFilter(Clean(orderNumber), Clean(eventType), Clean(actor), Clean(outcome), Clean(evidence), from, to);
        return await investigation.ListAsync(scope, filter, sort == "oldest", take, before, after, cancellationToken);
    }

    /// <summary>Everything that is known about one entry. An entry outside the Auditor's scope is "not found", like one that does not exist.</summary>
    [HttpGet("{sequence:int}")]
    public async Task<ActionResult<LedgerEventDetailView>> Get([Range(0, int.MaxValue)] int sequence, CancellationToken cancellationToken) =>
        await investigation.DetailAsync(await queries.AuditorScopeAsync(User, cancellationToken), sequence, cancellationToken) is { } detail ? detail : NotFound();

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
