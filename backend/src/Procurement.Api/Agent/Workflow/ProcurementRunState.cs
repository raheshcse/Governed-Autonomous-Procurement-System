using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Agent;

public enum Route
{
    Next,
    Answer,
    Search,
    Evaluate,
    Select,
    Finish,
}

/// <summary>The typed, in-memory state of ONE run. It is passed from step to step and thrown away afterwards (nothing is stored in the database).</summary>
public sealed class ProcurementRunState
{
    public ProcurementRunState(string runId, string conversationId, string message, IndustryOption industry, NormalizedRequest? previous, CatalogueToolbox toolbox)
    {
        RunId = runId;
        ConversationId = conversationId;
        Message = message;
        Industry = industry;
        Previous = previous;
        Toolbox = toolbox;
    }

    public string RunId { get; }

    public string ConversationId { get; }

    public string Message { get; }

    public IndustryOption Industry { get; }

    public NormalizedRequest? Previous { get; }

    public CatalogueToolbox Toolbox { get; }

    /// <summary>The saved conversation before this message.</summary>
    public ConversationContext Context { get; init; } = ConversationContext.Empty;

    public NormalizedRequest? Request { get; set; }

    public IReadOnlyList<MissingInformation> Missing { get; set; } = Array.Empty<MissingInformation>();

    public ProcurementPlan? Plan { get; set; }

    public List<ProposalOffer> Offers { get; } = new();

    public ProcurementProposal? Proposal { get; set; }

    public List<string> Assumptions { get; } = new();

    public List<string> Warnings { get; } = new();

    public RunStatus Status { get; set; } = RunStatus.NoEligibleCandidates;

    /// <summary>The cost centre the caller supplied, if any. Used only by governance; the agent workflow never reads it.</summary>
    public string? CostCentreCode { get; set; }

    public string? UserMessage { get; set; }

    /// <summary>Set when the run could not finish. Safe to show to the user.</summary>
    public string? FailureMessage { get; set; }

    public ModelFailureKind? FailureKind { get; set; }

    public Route Route { get; set; } = Route.Next;

    public int SearchAttempts { get; set; }

    public int StepCount { get; set; }

    public string? SearchHint { get; set; }
}
