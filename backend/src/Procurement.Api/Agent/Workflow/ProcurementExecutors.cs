using Microsoft.Agents.AI.Workflows;

namespace Procurement.Api.Agent;

// Each class below is ONE node of the workflow graph. They share the typed run state. A node that hits a model problem
// records a safe failure on the state and routes to Finish; it never throws to the framework and never loops forever.

public abstract class ProcurementStep : Executor<ProcurementRunState, ProcurementRunState>
{
    protected ProcurementStep(string id, IProcurementModel model, ProcurementAgentOptions options) : base(id)
    {
        Model = model;
        Settings = options;
    }

    protected IProcurementModel Model { get; }

    protected ProcurementAgentOptions Settings { get; }

    public sealed override async ValueTask<ProcurementRunState> HandleAsync(ProcurementRunState state, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        if (++state.StepCount > Settings.MaxWorkflowSteps)
        {
            Fail(state, ModelFailureKind.ProviderUnavailable, "The request took too many steps and was stopped.");
            return state;
        }

        try
        {
            await RunAsync(state, cancellationToken);
        }
        catch (ProcurementModelException ex)
        {
            Fail(state, ex.Kind, ex.Message);
        }

        return state;
    }

    protected abstract Task RunAsync(ProcurementRunState state, CancellationToken cancellationToken);

    protected static void Fail(ProcurementRunState state, ModelFailureKind kind, string message)
    {
        state.Status = RunStatus.Failed;
        state.FailureKind = kind;
        state.FailureMessage = message;
        state.Route = Route.Finish;
    }
}

/// <summary>Step 1: request intake. Checks the run has what it needs; nothing else.</summary>
public sealed class IntakeStep : ProcurementStep
{
    public IntakeStep(IProcurementModel model, ProcurementAgentOptions options) : base("intake", model, options) { }

    protected override Task RunAsync(ProcurementRunState state, CancellationToken cancellationToken)
    {
        if (!state.Industry.HasDemoDataset)
        {
            state.Status = RunStatus.NoEligibleCandidates;
            state.UserMessage = $"{state.Industry.DisplayName} has no catalogue data yet, so there is nothing to search. Choose General Procurement, Automotive & Logistics or Healthcare.";
            state.Route = Route.Finish;
        }

        return Task.CompletedTask;
    }
}

/// <summary>Step 2: normalise the request into structured fields (model proposes, backend validates).</summary>
public sealed class NormalizeStep : ProcurementStep
{
    public NormalizeStep(IProcurementModel model, ProcurementAgentOptions options) : base("normalize", model, options) { }

    protected override async Task RunAsync(ProcurementRunState state, CancellationToken cancellationToken)
    {
        NormalizedRequestDraft? draft = null;
        for (var attempt = 0; attempt <= Settings.MaxRetries && draft is null; attempt++)
        {
            try
            {
                draft = await Model.NormalizeAsync(new NormalizationInput(state.Message, state.Industry.DisplayName, state.Previous, state.Context), cancellationToken);
            }
            catch (ProcurementModelException ex) when (ex.Kind == ModelFailureKind.MalformedOutput && attempt < Settings.MaxRetries)
            {
                // Bounded retry of unreadable output only. Provider outages are not retried here.
            }
        }

        if (draft is null)
        {
            throw new ProcurementModelException(ModelFailureKind.MalformedOutput, "The AI returned a result that could not be read.");
        }

        // The quantity and budget must really be in the user's message; otherwise they are dropped and the agent asks.
        var grounded = RequestGrounding.Apply(draft, state.Message, out var notes);
        var askedAbout = grounded.Intent?.Trim().ToLowerInvariant() is "question" or "conversation" && MessageIntents.IsQuestion(state.Message);
        if (string.IsNullOrWhiteSpace(draft.ItemDescription) && draft.Quantity is null && !askedAbout && PlainRequest.Read(state.Message) is { } plain)
        {
            // The model found nothing in a message that plainly asks for something. The person is not asked for it again.
            (grounded.Intent, grounded.ItemDescription, grounded.Quantity) = (null, plain.Item, plain.Quantity);
            state.Assumptions.Add($"The AI did not read your request, so \"{plain.Item}\" and the quantity {plain.Quantity} were taken from your own words.");
        }

        if (MessageIntents.Decide(grounded, state.Message, state.Context, state.Previous) == MessageIntent.FollowUp)
        {
            state.Route = Route.Answer;
            return;
        }

        state.Warnings.AddRange(notes);
        state.Request = RequestNormalizer.FromDraft(grounded, state.Previous);
    }
}

/// <summary>Step 2b: a question about the conversation, or ordinary talk. The model explains the recorded facts; no purchase is started and nothing is changed.</summary>
public sealed class AnswerStep : ProcurementStep
{
    private const int MaxAnswerLength = 3000;

    public AnswerStep(IProcurementModel model, ProcurementAgentOptions options) : base("answer", model, options) { }

    protected override async Task RunAsync(ProcurementRunState state, CancellationToken cancellationToken)
    {
        string? answer = null;
        for (var attempt = 0; attempt <= Settings.MaxRetries && answer is null; attempt++)
        {
            try
            {
                var draft = await Model.AnswerAsync(new AnswerInput(state.Message, state.Industry.DisplayName, state.Context, state.Previous), cancellationToken);
                answer = TextSanitizer.Clean(draft.Answer, MaxAnswerLength);
            }
            catch (ProcurementModelException ex) when (ex.Kind == ModelFailureKind.MalformedOutput)
            {
                // Bounded retry of unreadable output only. After that, the recorded facts are given as they are.
            }
        }

        state.Status = RunStatus.Answered;
        state.UserMessage = answer ?? RecordedAnswer.From(state.Context);
        state.Route = Route.Finish;
    }
}

/// <summary>Step 3: clarification decision. If essential information is missing the run stops here and asks.</summary>
public sealed class ClarifyStep : ProcurementStep
{
    public ClarifyStep(IProcurementModel model, ProcurementAgentOptions options) : base("clarify", model, options) { }

    protected override Task RunAsync(ProcurementRunState state, CancellationToken cancellationToken)
    {
        state.Missing = MissingInformationDetector.Detect(state.Request!);
        if (state.Missing.Count > 0)
        {
            state.Status = RunStatus.ClarificationNeeded;
            state.UserMessage = "I need a little more information before I search: " + string.Join(" ", state.Missing.Select(m => m.Question));
            state.Route = Route.Finish;
        }

        return Task.CompletedTask;
    }
}

/// <summary>Step 4: bounded plan. The model may only choose from the allowed step kinds; anything else is dropped.</summary>
public sealed class PlanStepNode : ProcurementStep
{
    private static readonly PlanStepKind[] Allowed = Enum.GetValues<PlanStepKind>();

    public PlanStepNode(IProcurementModel model, ProcurementAgentOptions options) : base("plan", model, options) { }

    protected override async Task RunAsync(ProcurementRunState state, CancellationToken cancellationToken)
    {
        var steps = new List<PlanStep>();
        try
        {
            var draft = await Model.PlanAsync(new PlanningInput(state.Request!, state.Industry.DisplayName, Allowed), cancellationToken);
            foreach (var s in draft.Steps.Take(8))
            {
                if (Enum.TryParse<PlanStepKind>(s.Kind, true, out var kind) && Enum.IsDefined(kind) && TextSanitizer.Clean(s.Description, 200) is { } text)
                {
                    steps.Add(new PlanStep(kind, text));
                }
            }
        }
        catch (ProcurementModelException ex) when (ex.Kind == ModelFailureKind.MalformedOutput)
        {
            // The plan is informational. Fall through to the fixed default plan below.
        }

        if (steps.Count == 0)
        {
            steps.Add(new PlanStep(PlanStepKind.SearchCatalogue, "Search the catalogue for matching products."));
            steps.Add(new PlanStep(PlanStepKind.EvaluateCandidates, "Compare the candidates."));
            steps.Add(new PlanStep(PlanStepKind.ValidateProposal, "Check supplier status, stock and budget."));
            steps.Add(new PlanStep(PlanStepKind.BuildProposal, "Build a recommendation (no order is placed)."));
        }

        state.Plan = new ProcurementPlan(steps);
    }
}

/// <summary>Step 5: catalogue search. The model calls read-only tools; candidates come from the toolbox record, not model text.</summary>
public sealed class SearchStep : ProcurementStep
{
    public SearchStep(IProcurementModel model, ProcurementAgentOptions options) : base("search", model, options) { }

    protected override async Task RunAsync(ProcurementRunState state, CancellationToken cancellationToken)
    {
        state.SearchAttempts++;
        await Model.SearchCatalogueAsync(new SearchInput(state.Request!, state.Industry.DisplayName, state.SearchAttempts, state.SearchHint), state.Toolbox, cancellationToken);

        if (state.Toolbox.SeenProducts.Count > 0)
        {
            state.Route = Route.Evaluate;
            return;
        }

        if (state.SearchAttempts <= Settings.MaxRetries)
        {
            state.SearchHint = state.Toolbox.ToolErrorCount > 0
                ? "A tool failed earlier. Try the search again, with simpler words."
                : "Nothing matched. Try different or broader words and the category list.";
            state.Route = Route.Search;
            return;
        }

        state.Status = RunStatus.NoEligibleCandidates;
        state.UserMessage = state.Toolbox.ToolErrorCount > 0
            ? "The catalogue could not be searched reliably right now. Please try again."
            : "I could not find any matching products in this industry's catalogue.";
        state.Route = Route.Finish;
    }
}

/// <summary>Step 6: evaluate. Every candidate is run through the deterministic validator (totals, supplier status, stock, budget).</summary>
public sealed class EvaluateStep : ProcurementStep
{
    public EvaluateStep(IProcurementModel model, ProcurementAgentOptions options) : base("evaluate", model, options) { }

    protected override Task RunAsync(ProcurementRunState state, CancellationToken cancellationToken)
    {
        state.Offers.Clear();
        state.Offers.AddRange(state.Toolbox.SeenProducts.Select(p => ProposalValidator.Evaluate(p, state.Request!, state.Toolbox.DescriptionOf(p.Id))));

        if (state.Offers.Any(o => o.PassedValidation))
        {
            state.Route = Route.Select;
            return Task.CompletedTask;
        }

        var anyRelevant = state.Offers.Any(o => o.Checks.Any(c => c.Code == "relevance" && c.Status == ValidationStatus.Passed));

        if (state.SearchAttempts <= Settings.MaxRetries)
        {
            state.SearchHint = anyRelevant
                ? "Earlier candidates failed validation (supplier status, stock or budget). Look for other products or suppliers."
                : "None of the earlier results was the requested item. Search again using the item's own name.";
            state.Route = Route.Search;
            return Task.CompletedTask;
        }

        state.Status = RunStatus.NoEligibleCandidates;
        state.UserMessage = anyRelevant
            ? "I found matching products, but none passed validation (approved supplier, active, in stock, within budget)."
            : $"I could not find a suitable match for \"{state.Request!.ItemDescription}\" in this industry's catalogue. Other products were found but none is the item you asked for, so I am not recommending anything.";
        state.Route = Route.Finish;
        return Task.CompletedTask;
    }
}

/// <summary>Steps 7-8: the model ranks only validated candidates; the backend re-checks the ids and builds the proposal.</summary>
public sealed class SelectStep : ProcurementStep
{
    public SelectStep(IProcurementModel model, ProcurementAgentOptions options) : base("select", model, options) { }

    protected override async Task RunAsync(ProcurementRunState state, CancellationToken cancellationToken)
    {
        var passing = state.Offers.Where(o => o.PassedValidation).ToList();
        var candidates = state.Toolbox.SeenProducts.Where(p => passing.Any(o => o.ProductId == p.Id)).ToList();
        var allowed = candidates.Select(c => c.Id).ToHashSet();

        List<ProposalOffer>? ordered = null;
        string? rationale = null;
        string? feedback = null;

        for (var attempt = 0; attempt <= Settings.MaxRetries && ordered is null; attempt++)
        {
            try
            {
                var draft = await Model.SelectAsync(new SelectionInput(state.Request!, state.Industry.DisplayName, candidates, feedback), cancellationToken);
                var ids = draft.SelectedProductIds.Where(allowed.Contains).Distinct().Take(3).ToList();
                if (ids.Count > 0)
                {
                    ordered = ids.Select(id => passing.First(o => o.ProductId == id)).ToList();
                    rationale = draft.Rationale;
                    state.Assumptions.AddRange(TextSanitizer.CleanList(draft.Assumptions, 5, 200));
                }
                else
                {
                    feedback = "None of your ids were in the candidate list. Choose only from the list.";
                }
            }
            catch (ProcurementModelException ex) when (ex.Kind == ModelFailureKind.MalformedOutput)
            {
                feedback = "Your last answer could not be read. Return the structured result only.";
            }
        }

        if (ordered is null)
        {
            // Retries used up: fall back to the cheapest validated option, and say so. No silent success.
            ordered = passing.OrderBy(o => o.TotalCents ?? long.MaxValue).Take(3).ToList();
            rationale = null;
            state.Warnings.Add("The AI's ranking could not be used, so the cheapest validated option was recommended.");
        }

        var chosen = ordered;
        var rest = passing.Where(o => chosen.All(s => s.ProductId != o.ProductId));
        state.Proposal = ProposalBuilder.Build(chosen.Concat(rest).ToList(), rationale);
        state.Status = state.Proposal is null ? RunStatus.NoEligibleCandidates : RunStatus.ProposalReady;
        state.UserMessage = state.Proposal is null
            ? "No candidate passed validation."
            : $"I recommend {state.Proposal.Recommended.ProductName} from {state.Proposal.Recommended.SupplierName}." + RunNotices.RecommendationOnly;
        state.Route = Route.Finish;
    }
}

/// <summary>
/// Final node: yields the finished state as the workflow output.
/// MAF only lets an executor yield output types it has declared; without this attribute YieldOutputAsync throws
/// "Cannot output object of type ProcurementRunState" and every run fails (this was the Phase 5 test failure).
/// </summary>
[YieldsOutput(typeof(ProcurementRunState))]
public sealed class FinalizeStep : Executor<ProcurementRunState>
{
    public FinalizeStep() : base("finalize") { }

    public override async ValueTask HandleAsync(ProcurementRunState state, IWorkflowContext context, CancellationToken cancellationToken = default)
    {
        await context.YieldOutputAsync(state, cancellationToken);
    }
}
