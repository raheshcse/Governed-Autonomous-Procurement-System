using System.Reflection;
using Microsoft.Agents.AI.Workflows;
using Procurement.Api.Agent;

// MAF also defines a RunStatus; this alias makes the application enum the one used in this file.
using RunStatus = Procurement.Api.Agent.RunStatus;

namespace Procurement.Api.Tests.Agent;

/// <summary>Runs the real MAF workflow with a scripted model and an in-memory catalogue.</summary>
public class ProcurementWorkflowTests
{
    private static readonly ProcurementAgentOptions Options = new() { MaxRetries = 2, MaxWorkflowSteps = 30, MaxToolCalls = 12 };

    private static (ProcurementRunService Service, FakeCatalogueQueries Catalogue, InMemoryConversationContextStore Store) Create(ScriptedModel model, ProcurementAgentOptions? options = null)
    {
        var catalogue = new FakeCatalogueQueries();
        var store = new InMemoryConversationContextStore();
        return (new ProcurementRunService(catalogue, model, options ?? Options, store), catalogue, store);
    }

    private static ProcurementRunRequest Request(string message = "I need 40 safety helmets", string industry = "general", string? conversation = null) =>
        new() { Message = message, IndustryCode = industry, ConversationId = conversation };

    [Fact]
    public async Task Successful_run_returns_a_proposal_with_backend_calculated_total_and_no_order()
    {
        var model = new ScriptedModel();
        var (service, _, _) = Create(model);

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(RunStatus.ProposalReady, result.Status);
        var offer = result.Proposal!.Recommended;
        Assert.Equal(1, offer.ProductId);
        Assert.Equal(2500L * 40, offer.TotalCents);
        Assert.Equal(offer.TotalCents, offer.SubtotalCents);
        Assert.False(result.PurchaseOrderCreated);
        Assert.Contains("No purchase order", result.Notice);
        Assert.All(result.Plan!.Steps, s => Assert.True(Enum.IsDefined(s.Kind)));
        Assert.Single(result.Plan.Steps); // the disallowed "PlaceOrder" step was dropped
        Assert.NotEmpty(result.Proposal.Unknowns);
    }

    [Fact]
    public async Task Suspended_pending_and_inactive_products_are_never_recommended()
    {
        var model = new ScriptedModel
        {
            Select = input => new SelectionDraft { SelectedProductIds = { 2, 3, 6 } }, // all ineligible, not in the candidate list
        };
        var (service, _, _) = Create(model);

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(RunStatus.ProposalReady, result.Status);
        Assert.Equal(1, result.Proposal!.Recommended.ProductId); // fell back to the cheapest VALID option
        Assert.Contains(result.Warnings, w => w.Contains("could not be used"));
        Assert.Equal(Options.MaxRetries + 1, model.SelectCalls); // bounded retries
        Assert.Contains(result.RejectedCandidates, o => o.ProductId == 2);
        Assert.Contains(result.RejectedCandidates, o => o.ProductId == 3);
        Assert.DoesNotContain(result.Proposal.Alternatives, o => o.ProductId is 2 or 3 or 6);
    }

    [Fact]
    public async Task Missing_quantity_stops_for_clarification_without_searching()
    {
        var model = new ScriptedModel { Normalize = _ => new NormalizedRequestDraft { ItemDescription = "safety helmets" } };
        var (service, _, _) = Create(model);

        var result = await service.RunAsync(Request("I need safety helmets"), default);

        Assert.Equal(RunStatus.ClarificationNeeded, result.Status);
        Assert.Contains(result.MissingInformation, m => m.Field == "quantity");
        Assert.Equal(0, model.SearchCalls);
        Assert.Null(result.Proposal);
    }

    [Fact]
    public async Task Clarification_answer_continues_the_same_request_without_asking_again()
    {
        var model = new ScriptedModel
        {
            Normalize = input => input.Previous is null
                ? new NormalizedRequestDraft { ItemDescription = "safety helmets" }
                : new NormalizedRequestDraft { Quantity = 10 },
        };
        var (service, _, _) = Create(model);

        var first = await service.RunAsync(Request("safety helmets"), default);
        var second = await service.RunAsync(Request("10 please", conversation: first.ConversationId), default);

        Assert.Equal(RunStatus.ClarificationNeeded, first.Status);
        Assert.Equal(RunStatus.ProposalReady, second.Status);
        Assert.Equal("safety helmets", second.NormalizedRequest!.ItemDescription);
        Assert.Equal(10, second.NormalizedRequest.Quantity);
    }

    [Fact]
    public async Task No_matching_products_retries_a_bounded_number_of_times_then_reports_none()
    {
        var model = new ScriptedModel { Search = (_, tools) => tools.SearchProductsAsync("unobtainium") };
        var (service, _, _) = Create(model);

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(RunStatus.NoEligibleCandidates, result.Status);
        Assert.Equal(Options.MaxRetries + 1, model.SearchCalls);
        Assert.Null(result.Proposal);
        Assert.False(result.PurchaseOrderCreated);
    }

    [Fact]
    public async Task Over_budget_candidates_fail_validation()
    {
        var model = new ScriptedModel
        {
            Normalize = _ => new NormalizedRequestDraft { ItemDescription = "safety helmets", Quantity = 40, BudgetAmount = 100m, Currency = "NZD" },
        };
        var (service, _, _) = Create(model);

        var result = await service.RunAsync(Request("I need 40 safety helmets, budget 100 NZD"), default);

        Assert.Equal(RunStatus.NoEligibleCandidates, result.Status);
        Assert.Contains(result.RejectedCandidates, o => o.Checks.Any(c => c.Code == "budget" && c.Status == ValidationStatus.Failed));
        Assert.Equal(Options.MaxRetries + 1, model.SearchCalls);
    }

    [Fact]
    public async Task A_recoverable_tool_error_is_retried_and_then_succeeds()
    {
        var model = new ScriptedModel();
        var (service, catalogue, _) = Create(model);
        catalogue.FailuresRemaining = 1; // the first catalogue read throws; the toolbox hides the details

        var result = await service.RunAsync(Request(), default);

        Assert.Equal(RunStatus.ProposalReady, result.Status);
        Assert.Equal(2, model.SearchCalls);
    }

    [Fact]
    public async Task A_provider_failure_is_reported_not_faked()
    {
        var model = new ScriptedModel
        {
            Normalize = _ => throw new ProcurementModelException(ModelFailureKind.ProviderUnavailable, "The AI provider is unavailable right now."),
        };
        var (service, _, _) = Create(model);

        var ex = await Assert.ThrowsAsync<ProcurementModelException>(() => service.RunAsync(Request(), default));

        Assert.Equal(ModelFailureKind.ProviderUnavailable, ex.Kind);
    }

    [Fact]
    public async Task A_quantity_the_user_never_wrote_is_ignored_and_the_agent_asks()
    {
        var model = new ScriptedModel { Normalize = _ => new NormalizedRequestDraft { ItemDescription = "safety helmets", Quantity = 99 } };
        var (service, _, _) = Create(model);

        var result = await service.RunAsync(Request("I need some safety helmets"), default);

        Assert.Equal(RunStatus.ClarificationNeeded, result.Status);
        Assert.Contains(result.MissingInformation, m => m.Field == "quantity");
        Assert.Contains(result.Warnings, w => w.Contains("quantity"));
        Assert.Equal(0, model.SearchCalls);
    }

    [Fact]
    public async Task A_budget_the_user_never_wrote_is_ignored_not_enforced_or_invented()
    {
        var model = new ScriptedModel { Normalize = _ => new NormalizedRequestDraft { ItemDescription = "safety helmets", Quantity = 40, BudgetAmount = 100m, Currency = "NZD" } };
        var (service, _, _) = Create(model);

        var result = await service.RunAsync(Request("I need 40 safety helmets"), default);

        Assert.Equal(RunStatus.ProposalReady, result.Status);
        Assert.Null(result.NormalizedRequest!.BudgetCents);
        Assert.Contains(result.Warnings, w => w.Contains("budget"));
    }

    [Fact]
    public async Task A_clarification_cannot_be_continued_in_a_different_industry()
    {
        var previousSeen = new List<NormalizedRequest?>();
        var model = new ScriptedModel
        {
            Normalize = input =>
            {
                previousSeen.Add(input.Previous);
                return new NormalizedRequestDraft { ItemDescription = "safety helmets" }; // never a quantity: always asks
            },
        };
        var (service, _, _) = Create(model);

        var first = await service.RunAsync(Request("safety helmets", industry: "general"), default);
        await service.RunAsync(Request("safety helmets", industry: "healthcare", conversation: first.ConversationId), default);
        await service.RunAsync(Request("safety helmets", industry: "healthcare", conversation: first.ConversationId), default);

        Assert.Null(previousSeen[0]);
        Assert.Null(previousSeen[1]); // general -> healthcare: the saved request is not reused
        Assert.NotNull(previousSeen[2]); // healthcare -> healthcare: it is
    }

    [Fact]
    public void The_final_step_declares_the_output_type_it_yields()
    {
        // Regression guard: MAF rejects YieldOutputAsync for an undeclared type, which failed every run.
        var declared = typeof(FinalizeStep).GetCustomAttributes<YieldsOutputAttribute>().Select(a => a.Type);
        Assert.Contains(typeof(ProcurementRunState), declared);
    }

    [Fact]
    public async Task An_unexpected_workflow_error_has_a_safe_message_and_keeps_its_cause_internally()
    {
        var model = new ScriptedModel { Normalize = _ => throw new InvalidOperationException("internal detail sk-leak") };
        var (service, _, _) = Create(model);

        var ex = await Assert.ThrowsAsync<ProcurementModelException>(() => service.RunAsync(Request(), default));

        Assert.DoesNotContain("sk-leak", ex.Message);
        Assert.DoesNotContain("internal detail", ex.Message);
        Assert.NotNull(ex.InnerException); // the cause is available to developers and logs, not to API callers
    }

    [Fact]
    public async Task Malformed_normalisation_is_retried_only_up_to_the_limit()
    {
        var model = new ScriptedModel { Normalize = _ => throw new ProcurementModelException(ModelFailureKind.MalformedOutput, "bad") };
        var (service, _, _) = Create(model);

        await Assert.ThrowsAsync<ProcurementModelException>(() => service.RunAsync(Request(), default));

        Assert.Equal(Options.MaxRetries + 1, model.NormalizeCalls);
    }

    [Fact]
    public async Task Unconfigured_agent_fails_clearly_without_pretending()
    {
        var catalogue = new FakeCatalogueQueries();
        var service = new ProcurementRunService(catalogue, new UnconfiguredProcurementModel("The OpenAI API key is not configured."), Options, new InMemoryConversationContextStore());

        var ex = await Assert.ThrowsAsync<ProcurementModelException>(() => service.RunAsync(Request(), default));

        Assert.Equal(ModelFailureKind.NotConfigured, ex.Kind);
        Assert.DoesNotContain("sk-", ex.Message);
    }

    [Fact]
    public async Task Unknown_industry_is_rejected()
    {
        var (service, _, _) = Create(new ScriptedModel());
        await Assert.ThrowsAsync<UnknownIndustryException>(() => service.RunAsync(Request(industry: "nope"), default));
    }

    [Fact]
    public async Task An_industry_without_catalogue_data_does_not_search()
    {
        var model = new ScriptedModel();
        var (service, _, _) = Create(model);

        var result = await service.RunAsync(Request(industry: "manufacturing"), default);

        Assert.Equal(RunStatus.NoEligibleCandidates, result.Status);
        Assert.Equal(0, model.SearchCalls);
        Assert.Contains("no catalogue data", result.Message);
    }

    [Fact]
    public async Task The_workflow_step_limit_stops_runaway_runs()
    {
        var model = new ScriptedModel { Search = (_, tools) => tools.SearchProductsAsync("unobtainium") };
        var (service, _, _) = Create(model, new ProcurementAgentOptions { MaxRetries = 5, MaxWorkflowSteps = 5, MaxToolCalls = 12 });

        await Assert.ThrowsAsync<ProcurementModelException>(() => service.RunAsync(Request(), default));
    }
}
