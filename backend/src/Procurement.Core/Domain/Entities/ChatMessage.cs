using Procurement.Core.Domain.Enums;

namespace Procurement.Core.Domain.Entities;

/// <summary>One message in a conversation between the user and the AI assistant.</summary>
public class ChatMessage
{
    public int Id { get; set; }

    /// <summary>Groups the messages of one conversation.</summary>
    public string ConversationId { get; set; } = string.Empty;

    public ChatMessageRole Role { get; set; }
    public string Content { get; set; } = string.Empty;

    /// <summary>The draft order this message relates to, if any.</summary>
    public int? OrderId { get; set; }
    public Order? Order { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
