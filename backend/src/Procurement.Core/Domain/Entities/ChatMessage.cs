using Procurement.Core.Domain.Enums;

namespace Procurement.Core.Domain.Entities;

/// <summary>One message in a conversation between the user and the AI assistant.</summary>
public class ChatMessage
{
    public int Id { get; set; }

    /// <summary>Groups the messages of one conversation.</summary>
    public string ConversationId { get; set; } = string.Empty;

    public AssistantConversation? Conversation { get; set; }

    public ChatMessageRole Role { get; set; }
    public string Content { get; set; } = string.Empty;

    /// <summary>Correlates both messages in one submitted turn and makes retries idempotent.</summary>
    public string? ClientMessageId { get; set; }

    /// <summary>The safe, user-visible structured result needed to restore an agent response card.</summary>
    public string? RunResponseJson { get; set; }

    public string? CostCentreCode { get; set; }

    /// <summary>The product ids shown by a local offline-demo response, if any.</summary>
    public string? OfflineProductIdsJson { get; set; }

    /// <summary>The draft order this message relates to, if any.</summary>
    public int? OrderId { get; set; }
    public Order? Order { get; set; }

    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;
}
