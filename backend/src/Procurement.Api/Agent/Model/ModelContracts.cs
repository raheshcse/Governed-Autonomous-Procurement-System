using System.ComponentModel;
using System.Text.Json.Serialization;

namespace Procurement.Api.Agent;

// ---- What the language model is asked to produce. These are DRAFTS: the backend checks and cleans every one. ----

public sealed class NormalizedRequestDraft
{
    [JsonPropertyName("intent")]
    [Description("What the message is. 'procurement': the user wants a product recommended, found, bought or ordered, changes such a request, or answers a question about it. 'question': the user asks about, or wants an explanation of, an earlier recommendation, a governance check, an order or how this works. 'conversation': a greeting, thanks or other talk.")]
    public string? Intent { get; set; }

    [JsonPropertyName("item_description")]
    [Description("What the user wants to buy, in their words (for example 'safety helmets'). Null if not stated.")]
    public string? ItemDescription { get; set; }

    [JsonPropertyName("category_hint")]
    [Description("A catalogue category the request clearly points to. Null if not stated.")]
    public string? CategoryHint { get; set; }

    [JsonPropertyName("quantity")]
    [Description("Whole number of units requested. Null if the user did not state a quantity. Never guess.")]
    public int? Quantity { get; set; }

    [JsonPropertyName("budget_amount")]
    [Description("Maximum total budget as a plain number in major currency units (3000 for 3,000). Null if not stated.")]
    public decimal? BudgetAmount { get; set; }

    [JsonPropertyName("currency")]
    [Description("Three-letter currency code of the budget (NZD, USD...). Null if the user gave no budget currency. Never guess.")]
    public string? Currency { get; set; }

    [JsonPropertyName("delivery_location")]
    [Description("Where the goods should go. Null if not stated.")]
    public string? DeliveryLocation { get; set; }

    [JsonPropertyName("deadline")]
    [Description("When the goods are needed, as the user wrote it. Null if not stated.")]
    public string? Deadline { get; set; }

    [JsonPropertyName("specifications")]
    [Description("Product specifications the user stated (size, colour, standard...). Empty if none.")]
    public List<string> Specifications { get; set; } = new();

    [JsonPropertyName("additional_constraints")]
    [Description("Any other procurement constraints the user stated. Empty if none.")]
    public List<string> AdditionalConstraints { get; set; } = new();
}

public sealed class AnswerDraft
{
    [JsonPropertyName("answer")]
    [Description("The answer to the user's last message, in plain text, at most about 150 words.")]
    public string Answer { get; set; } = string.Empty;
}

public sealed class PlanStepDraft
{
    [JsonPropertyName("kind")]
    [Description("One of: SearchCatalogue, EvaluateCandidates, ValidateProposal, BuildProposal.")]
    public string Kind { get; set; } = string.Empty;

    [JsonPropertyName("description")]
    [Description("One short sentence about what this step will do for this request.")]
    public string Description { get; set; } = string.Empty;
}

public sealed class PlanDraft
{
    [JsonPropertyName("steps")]
    [Description("The ordered steps for this request. Only the allowed step kinds may be used.")]
    public List<PlanStepDraft> Steps { get; set; } = new();
}

public sealed class SelectionDraft
{
    [JsonPropertyName("selected_product_ids")]
    [Description("Catalogue product ids chosen from the candidate list, best first, at most three. Use only ids from the list.")]
    public List<int> SelectedProductIds { get; set; } = new();

    [JsonPropertyName("rationale")]
    [Description("Two or three sentences explaining the choice using only facts from the candidate list. Do not state totals.")]
    public string Rationale { get; set; } = string.Empty;

    [JsonPropertyName("assumptions")]
    [Description("Assumptions made, if any. Empty if none.")]
    public List<string> Assumptions { get; set; } = new();
}

// ---- Inputs handed to the model layer ----

public sealed record NormalizationInput(string Message, string IndustryName, NormalizedRequest? Previous, ConversationContext Context);

/// <summary>A question, and everything it may be answered from.</summary>
public sealed record AnswerInput(string Message, string IndustryName, ConversationContext Context, NormalizedRequest? OpenRequest);

public sealed record PlanningInput(NormalizedRequest Request, string IndustryName, IReadOnlyList<PlanStepKind> AllowedSteps);

public sealed record SearchInput(NormalizedRequest Request, string IndustryName, int Attempt, string? Hint);

public sealed record SelectionInput(NormalizedRequest Request, string IndustryName, IReadOnlyList<ProductSummary> Candidates, string? Feedback);

// ---- Failures from the model layer ----

public enum ModelFailureKind
{
    NotConfigured,
    ProviderUnavailable,
    MalformedOutput,
}

/// <summary>Thrown by the model layer. The message is safe to show to a user (no keys, no provider internals).</summary>
public sealed class ProcurementModelException : Exception
{
    public ProcurementModelException(ModelFailureKind kind, string message, Exception? inner = null)
        : base(message, inner) => Kind = kind;

    public ModelFailureKind Kind { get; }
}

/// <summary>
/// The only way the workflow talks to a language model. The real implementation uses Microsoft Agent Framework with
/// OpenAI; tests use a scripted fake. The model never touches the database: for catalogue facts it can only call the
/// read-only <see cref="CatalogueToolbox"/> that is handed to <see cref="SearchCatalogueAsync"/>.
/// </summary>
public interface IProcurementModel
{
    /// <summary>Null when the model can be used; otherwise a safe, user-readable reason.</summary>
    string? ConfigurationProblem { get; }

    Task<NormalizedRequestDraft> NormalizeAsync(NormalizationInput input, CancellationToken cancellationToken);

    /// <summary>Answers a question about the conversation from the recorded facts in the input. It has no tools: it can look nothing up and change nothing.</summary>
    Task<AnswerDraft> AnswerAsync(AnswerInput input, CancellationToken cancellationToken);

    Task<PlanDraft> PlanAsync(PlanningInput input, CancellationToken cancellationToken);

    /// <summary>The model searches by calling the toolbox. What it found is recorded by the toolbox, not trusted from its text.</summary>
    Task SearchCatalogueAsync(SearchInput input, CatalogueToolbox tools, CancellationToken cancellationToken);

    Task<SelectionDraft> SelectAsync(SelectionInput input, CancellationToken cancellationToken);
}

/// <summary>Used when the provider is not configured. It never pretends: every call fails with a clear reason.</summary>
public sealed class UnconfiguredProcurementModel : IProcurementModel
{
    public UnconfiguredProcurementModel(string problem) => ConfigurationProblem = problem;

    public string? ConfigurationProblem { get; }

    private ProcurementModelException Fail() => new(ModelFailureKind.NotConfigured, ConfigurationProblem ?? "The procurement agent is not configured.");

    public Task<NormalizedRequestDraft> NormalizeAsync(NormalizationInput input, CancellationToken cancellationToken) => throw Fail();

    public Task<AnswerDraft> AnswerAsync(AnswerInput input, CancellationToken cancellationToken) => throw Fail();

    public Task<PlanDraft> PlanAsync(PlanningInput input, CancellationToken cancellationToken) => throw Fail();

    public Task SearchCatalogueAsync(SearchInput input, CatalogueToolbox tools, CancellationToken cancellationToken) => throw Fail();

    public Task<SelectionDraft> SelectAsync(SelectionInput input, CancellationToken cancellationToken) => throw Fail();
}
