namespace Procurement.Core.Domain.Entities;

/// <summary>A persistent conversation owned by one signed-in requester.</summary>
public sealed class AssistantConversation
{
    public string Id { get; set; } = string.Empty;

    public string OwnerUserId { get; set; } = string.Empty;

    public string Title { get; set; } = "New Chat";

    public string? IndustryCode { get; set; }

    public DateTime CreatedAtUtc { get; set; }

    public DateTime LastUpdatedAtUtc { get; set; }

    public ICollection<ChatMessage> Messages { get; } = new List<ChatMessage>();
}
