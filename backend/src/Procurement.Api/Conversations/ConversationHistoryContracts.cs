using System.ComponentModel.DataAnnotations;
using Procurement.Api.Presentation;
using Procurement.Core.Domain.Enums;

namespace Procurement.Api.Conversations;

/// <summary>A conversation in the signed-in requester's history.</summary>
public sealed record ConversationSummaryResponse(
    string Id,
    string Title,
    string? IndustryCode,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset LastUpdatedAtUtc,
    int MessageCount);

/// <summary>A page of the requester's conversations, newest first.</summary>
public sealed record ConversationListResponse(
    IReadOnlyList<ConversationSummaryResponse> Conversations,
    bool HasMore,
    int NextSkip);

/// <summary>A persisted user or assistant message in chronological order.</summary>
public sealed record ConversationMessageResponse(
    int Id,
    ChatMessageRole Role,
    string Content,
    DateTimeOffset CreatedAtUtc,
    string? Source,
    RequesterRunView? Run,
    string? CostCentreCode,
    IReadOnlyList<int>? MatchedProductIds,
    string? ClientMessageId);

/// <summary>A page of messages belonging to one conversation.</summary>
public sealed record ConversationHistoryResponse(
    ConversationSummaryResponse Conversation,
    IReadOnlyList<ConversationMessageResponse> Messages,
    bool HasMore,
    int? NextBeforeMessageId);

/// <summary>Creates an empty conversation for the signed-in requester.</summary>
public sealed record CreateConversationRequest
{
    /// <summary>The active catalogue industry, used to restore the assistant context when reopening.</summary>
    [StringLength(64)]
    public string? IndustryCode { get; init; }
}

/// <summary>A complete, local-only catalogue demonstration turn.</summary>
public sealed record SaveOfflineTurnRequest
{
    /// <summary>A client-generated turn identifier reused if this request is retried.</summary>
    [Required, StringLength(64, MinimumLength = 16)]
    public required string ClientMessageId { get; init; }

    /// <summary>The requester's visible message.</summary>
    [Required, StringLength(2000, MinimumLength = 1)]
    public required string UserMessage { get; init; }

    /// <summary>The labelled offline demonstration response.</summary>
    [Required, StringLength(8000, MinimumLength = 1)]
    public required string AssistantMessage { get; init; }

    /// <summary>Catalogue product ids displayed by the offline demonstration.</summary>
    [MaxLength(100)]
    public int[] MatchedProductIds { get; init; } = [];
}

/// <summary>Raised when a client reuses a turn id for different message content.</summary>
public sealed class ConversationMessageConflictException(string message) : Exception(message);
