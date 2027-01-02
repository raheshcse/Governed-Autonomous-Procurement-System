using Microsoft.Agents.AI.Workflows;

namespace Procurement.Api.Agent;

/// <summary>
/// Builds the explicit, deterministic workflow graph (Microsoft Agent Framework):
///
///   intake -> normalize -> clarify --(missing info)--------------------------------> finalize
///                             |      normalize --(a question or conversation)--> answer --> finalize
///                             |
///                             +--> plan -> search <-> (retry, bounded) ; search -> evaluate -> select -> finalize
///                                            |             evaluate --(nothing passes, retries left)--> search
///                                            +--(nothing found, retries used)--> finalize
///
/// Branches are decided by plain code on the typed state, never by the model. Loops are bounded by MaxRetries and MaxWorkflowSteps.
/// </summary>
public static class ProcurementWorkflowFactory
{
    public static Workflow Build(IProcurementModel model, ProcurementAgentOptions options)
    {
        var intake = new IntakeStep(model, options);
        var normalize = new NormalizeStep(model, options);
        var answer = new AnswerStep(model, options);
        var clarify = new ClarifyStep(model, options);
        var plan = new PlanStepNode(model, options);
        var search = new SearchStep(model, options);
        var evaluate = new EvaluateStep(model, options);
        var select = new SelectStep(model, options);
        var finalize = new FinalizeStep();

        static bool Is(object? message, Route route) => message is ProcurementRunState s && s.Route == route;
        static bool Done(object? message) => Is(message, Route.Finish);

        return new WorkflowBuilder(intake)
            .AddEdge(intake, finalize, condition: (object? m) => Done(m))
            .AddEdge(intake, normalize, condition: (object? m) => !Done(m))
            .AddEdge(normalize, finalize, condition: (object? m) => Done(m))
            .AddEdge(normalize, answer, condition: (object? m) => Is(m, Route.Answer))
            .AddEdge(normalize, clarify, condition: (object? m) => !Done(m) && !Is(m, Route.Answer))
            .AddEdge(answer, finalize)
            .AddEdge(clarify, finalize, condition: (object? m) => Done(m))
            .AddEdge(clarify, plan, condition: (object? m) => !Done(m))
            .AddEdge(plan, finalize, condition: (object? m) => Done(m))
            .AddEdge(plan, search, condition: (object? m) => !Done(m))
            .AddEdge(search, search, condition: (object? m) => Is(m, Route.Search))
            .AddEdge(search, evaluate, condition: (object? m) => Is(m, Route.Evaluate))
            .AddEdge(search, finalize, condition: (object? m) => Done(m))
            .AddEdge(evaluate, search, condition: (object? m) => Is(m, Route.Search))
            .AddEdge(evaluate, select, condition: (object? m) => Is(m, Route.Select))
            .AddEdge(evaluate, finalize, condition: (object? m) => Done(m))
            .AddEdge(select, finalize)
            .WithOutputFrom(finalize)
            .Build();
    }
}
