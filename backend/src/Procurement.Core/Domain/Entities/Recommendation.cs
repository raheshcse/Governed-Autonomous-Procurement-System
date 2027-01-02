namespace Procurement.Core.Domain.Entities;

/// <summary>
/// A recommendation the agent made for one signed-in person, saved by the server so that a later submission can only use what was really recommended: the client sends its id,
/// never its contents. It is not an order and it approves nothing.
/// </summary>
public class Recommendation
{
    /// <summary>The agent run id.</summary>
    public string Id { get; set; } = string.Empty;

    public string RequesterUserId { get; set; } = string.Empty;
    public DateTime CreatedAtUtc { get; set; } = DateTime.UtcNow;

    /// <summary>The system identity of the agent that produced it.</summary>
    public string AgentId { get; set; } = string.Empty;

    /// <summary>The governed proposal (product, supplier, quantity, price, cost centre) as JSON.</summary>
    public string ProposalJson { get; set; } = string.Empty;

    /// <summary>SHA-256 of the canonical form of the proposal when it was saved.</summary>
    public string ProposalHash { get; set; } = string.Empty;

    /// <summary>The governance result shown to the requester at the time (a preview; governance runs again at submission).</summary>
    public string? GovernanceJson { get; set; }

    public string? Deadline { get; set; }
}
