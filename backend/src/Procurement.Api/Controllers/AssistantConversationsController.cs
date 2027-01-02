using System.ComponentModel.DataAnnotations;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Procurement.Api.Agent;
using Procurement.Api.Conversations;
using Procurement.Api.Identity;
using Procurement.Identity;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Controllers;

/// <summary>Read and manage the signed-in requester's own assistant conversation history.</summary>
[ApiController]
[Authorize(Policies.RequestProcurement)]
[Route("api/assistant/conversations")]
public sealed class AssistantConversationsController(
    IConversationHistoryService history,
    IConversationContextStore contextStore) : ControllerBase
{
    /// <summary>Lists the current requester's conversations, most recently updated first.</summary>
    [HttpGet]
    [ProducesResponseType(typeof(ConversationListResponse), StatusCodes.Status200OK)]
    public async Task<ActionResult<ConversationListResponse>> List(
        [FromQuery, Range(1, 100)] int take = 50,
        [FromQuery, Range(0, 10000)] int skip = 0,
        CancellationToken cancellationToken = default) =>
        Ok(await history.ListAsync(User.UserId()!, take, skip, cancellationToken));

    /// <summary>Creates an empty conversation for the signed-in requester.</summary>
    [HttpPost]
    [ProducesResponseType(typeof(ConversationSummaryResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<ConversationSummaryResponse>> Create(
        [FromBody] CreateConversationRequest request,
        CancellationToken cancellationToken)
    {
        if (request.IndustryCode is { } industryCode
            && !SampleIndustries.All.Any(i => string.Equals(i.Code, industryCode, StringComparison.OrdinalIgnoreCase)))
        {
            return Problem(title: "Unknown industry", detail: "Select a configured procurement industry.", statusCode: StatusCodes.Status400BadRequest);
        }

        var conversation = await history.CreateAsync(User.UserId()!, request.IndustryCode, cancellationToken);
        return CreatedAtAction(nameof(Get), new { conversationId = conversation.Id }, conversation);
    }

    /// <summary>Loads one conversation and a page of its messages, newest page first but messages in chronological order.</summary>
    [HttpGet("{conversationId}")]
    [ProducesResponseType(typeof(ConversationHistoryResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<ConversationHistoryResponse>> Get(
        string conversationId,
        [FromQuery, Range(1, 200)] int take = 100,
        [FromQuery, Range(1, int.MaxValue)] int? beforeMessageId = null,
        CancellationToken cancellationToken = default)
    {
        var result = await history.GetAsync(User.UserId()!, conversationId, take, beforeMessageId, cancellationToken);
        return result is null ? NotFound() : Ok(result);
    }

    /// <summary>Stores one completed, local-only catalogue demonstration turn.</summary>
    [HttpPost("{conversationId}/offline-turns")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    public async Task<IActionResult> SaveOfflineTurn(
        string conversationId,
        [FromBody] SaveOfflineTurnRequest request,
        CancellationToken cancellationToken)
    {
        if (request.MatchedProductIds.Any(id => id <= 0))
        {
            return Problem(title: "Invalid product selection", detail: "Product identifiers must be positive.", statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return await history.SaveOfflineTurnAsync(User.UserId()!, conversationId, request, cancellationToken)
                ? NoContent()
                : NotFound();
        }
        catch (ConversationMessageConflictException)
        {
            return Problem(title: "Message conflict", detail: "This turn identifier has already been used.", statusCode: StatusCodes.Status409Conflict);
        }
    }

    /// <summary>Permanently deletes one of the signed-in Requester's conversations and its messages.</summary>
    [HttpDelete("{conversationId}")]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Delete(string conversationId, CancellationToken cancellationToken)
    {
        if (!await history.DeleteAsync(User.UserId()!, conversationId, cancellationToken))
        {
            return NotFound();
        }

        contextStore.Remove(conversationId);
        return NoContent();
    }

    /// <summary>Permanently deletes only the signed-in requester's conversations and their messages.</summary>
    [HttpDelete]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    public async Task<IActionResult> Clear(CancellationToken cancellationToken)
    {
        var conversationIds = await history.ClearAsync(User.UserId()!, cancellationToken);
        foreach (var conversationId in conversationIds)
        {
            contextStore.Remove(conversationId);
        }

        return NoContent();
    }
}
