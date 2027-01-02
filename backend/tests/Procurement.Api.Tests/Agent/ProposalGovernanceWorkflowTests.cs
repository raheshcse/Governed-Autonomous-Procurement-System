using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Specifications;
using RunStatus = Procurement.Api.Agent.RunStatus;
using Procurement.Api.Tests.Identity;

namespace Procurement.Api.Tests.Agent;

/// <summary>
/// Phase 6.5: proves the real procurement run flow calls governance (agent proposal -> backend validation -> governance -> summary),
/// that a clear result approves nothing, and that every failure path is closed.
/// </summary>
public class ProposalGovernanceWorkflowTests : IClassFixture<CatalogueApiFactory>
{
    private static readonly ProcurementAgentOptions Options = new() { MaxRetries = 2, MaxWorkflowSteps = 30, MaxToolCalls = 12 };
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly CatalogueApiFactory _factory;

    public ProposalGovernanceWorkflowTests(CatalogueApiFactory factory) => _factory = factory;

    private sealed class RecordingGate : IProposalGovernanceGate
    {
        public Func<ProcurementRunState, ProposalGovernanceSummary> Result { get; set; } = _ => ProposalGovernanceGate.NotEvaluated();

        public List<ProcurementRunState> Seen { get; } = new();

        public Task<ProposalGovernanceSummary> EvaluateAsync(ProcurementRunState run, CancellationToken cancellationToken)
        {
            Seen.Add(run);
            return Task.FromResult(Result(run));
        }
    }

    private sealed class ThrowingGate : IProposalGovernanceGate
    {
        public Task<ProposalGovernanceSummary> EvaluateAsync(ProcurementRunState run, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("secret internal failure details");
    }

    private static ProcurementRunService Service(IProposalGovernanceGate? gate, ScriptedModel? model = null) =>
        new(new FakeCatalogueQueries(), model ?? new ScriptedModel(), Options, new InMemoryConversationContextStore(), null, gate);

    private static ProcurementRunRequest Request(string? costCentre = "MFG-001") =>
        new() { Message = "I need 40 safety helmets", IndustryCode = "general", CostCentreCode = costCentre };

    private static ProposalGovernanceSummary Cleared() => new(true, "Allowed", true, false, Array.Empty<GovernanceConditionSummary>(), "ok");

    private static async Task<ProcurementGovernanceService> BuildAsync()
    {
        var options = new GovernancePolicyOptions();
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(options);
        return new ProcurementGovernanceService(spec, options, new GovernanceEvidenceCollector(new SystemGovernanceClock()));
    }

    // ---------- the workflow really calls governance ----------

    [Fact]
    public async Task A_ready_proposal_is_sent_to_governance_exactly_once_with_catalogue_values()
    {
        var gate = new RecordingGate { Result = _ => Cleared() };

        var result = await Service(gate).RunAsync(Request(), default);

        Assert.Equal(RunStatus.ProposalReady, result.Status);
        var seen = Assert.Single(gate.Seen);
        Assert.Equal(result.RunId, seen.RunId);
        Assert.Equal("MFG-001", seen.CostCentreCode);
        Assert.Same(seen.Proposal, gate.Seen[0].Proposal);
        Assert.NotNull(result.Governance);
        Assert.True(result.Governance!.Evaluated);
    }

    [Fact]
    public async Task A_run_that_needs_clarification_is_not_sent_to_governance()
    {
        var gate = new RecordingGate();
        var model = new ScriptedModel { Normalize = _ => new NormalizedRequestDraft { ItemDescription = "safety helmets" } };

        var result = await Service(gate, model).RunAsync(Request(), default);

        Assert.Equal(RunStatus.ClarificationNeeded, result.Status);
        Assert.Empty(gate.Seen);
        Assert.Null(result.Governance);
    }

    [Fact]
    public async Task Without_a_governance_gate_the_recommendation_is_not_cleared_never_cleared_by_default()
    {
        var result = await Service(gate: null).RunAsync(Request(), default);

        Assert.False(result.Governance!.Evaluated);
        Assert.False(result.Governance.Cleared);
        Assert.Contains(result.Warnings, w => w.Contains("Governance did not clear"));
    }

    [Fact]
    public async Task A_gate_that_throws_fails_closed_without_leaking_the_error()
    {
        var result = await Service(new ThrowingGate()).RunAsync(Request(), default);

        Assert.False(result.Governance!.Cleared);
        Assert.Equal("Error", result.Governance.Decision);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(result, JsonOptions));
        Assert.False(result.PurchaseOrderCreated);
    }

    [Fact]
    public async Task A_cleared_result_does_not_approve_or_create_anything()
    {
        var result = await Service(new RecordingGate { Result = _ => Cleared() }).RunAsync(Request(), default);

        Assert.True(result.Governance!.Cleared);
        Assert.False(result.Governance.ProcurementApproved);
        Assert.False(result.PurchaseOrderCreated);
        Assert.Contains("No purchase order", result.Notice);
        Assert.Equal(RunStatus.ProposalReady, result.Status); // governance does not change the workflow status
    }

    [Fact]
    public async Task A_denied_result_adds_a_warning_and_is_not_cleared()
    {
        var denied = new ProposalGovernanceSummary(true, "Denied", false, false, Array.Empty<GovernanceConditionSummary>(), "no");

        var result = await Service(new RecordingGate { Result = _ => denied }).RunAsync(Request(), default);

        Assert.False(result.Governance!.Cleared);
        Assert.Contains(result.Warnings, w => w.Contains("Governance did not clear"));
    }

    [Fact]
    public async Task A_cancelled_request_is_not_swallowed_by_the_governance_step()
    {
        using var cts = new CancellationTokenSource();
        var gate = new RecordingGate { Result = _ => { cts.Cancel(); throw new OperationCanceledException(cts.Token); } };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Service(gate).RunAsync(Request(), cts.Token));
    }

    // ---------- the real gate and the real governance service ----------

    [Fact]
    public async Task The_real_gate_runs_all_six_conditions_and_denies_when_no_evidence_exists()
    {
        var gate = new ProposalGovernanceGate(await BuildAsync());

        var result = await Service(gate).RunAsync(Request(), default);

        Assert.True(result.Governance!.Evaluated);
        Assert.Equal("Denied", result.Governance.Decision);
        Assert.False(result.Governance.Cleared);
        Assert.False(result.Governance.ProcurementApproved);
        Assert.Equal(new[] { "INV-03", "INV-01", "INV-02", "INV-04", "PRE-01", "PRE-02" }, result.Governance.Conditions.Select(c => c.Code));
        Assert.False(result.PurchaseOrderCreated);
    }

    [Fact]
    public async Task A_run_without_a_proposal_is_not_evaluated_by_governance()
    {
        var offer = new FakeCatalogueQueries();
        var industry = Procurement.Infrastructure.Seeding.SampleIndustries.All.First(i => i.Code == "general");
        var run = new ProcurementRunState("run-9", "conv-9", "need helmets", industry, null, new CatalogueToolbox(offer, industry, 5));

        var gate = new ProposalGovernanceGate(await BuildAsync());
        var result = await gate.EvaluateAsync(run, CancellationToken.None);

        Assert.False(result.Evaluated);
        Assert.Equal("NotEvaluated", result.Decision);
        Assert.False(result.Cleared);
        Assert.False(result.ProcurementApproved);
        Assert.Empty(result.Conditions);
    }

    // ---------- the real API: everything wired in DI ----------

    private HttpClient Client() =>
        _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            foreach (var d in s.Where(d => d.ServiceType == typeof(IProcurementModel)).ToList())
            {
                s.Remove(d);
            }

            s.AddSingleton<IProcurementModel>(new ScriptedModel
            {
                Search = async (_, tools) =>
                {
                    var categories = await tools.GetCategoriesAsync();
                    foreach (var category in categories.Data!)
                    {
                        await tools.SearchProductsAsync(categoryId: category.Id, maxResults: 25);
                    }
                },
                Normalize = _ => new NormalizedRequestDraft { ItemDescription = "stapler", Quantity = 1 },
            });
        })).CreateClient();

    [Fact]
    public async Task The_real_endpoint_returns_a_governance_result_and_without_a_cost_centre_PRE_01_fails_closed()
    {
        var client = Client();
        var response = await client.PostAsJsonAsync("/api/procurement/runs", new { message = "I need 1 item", industryCode = "general" }, JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var run = (await RecordedRun.WithAsync(TestSignIn.ApplicationOf(client), await response.Content.ReadFromJsonAsync<JsonElement>())).Deserialize<ProcurementRunResponse>(JsonOptions)!;
        Assert.Equal(RunStatus.ProposalReady, run.Status);
        Assert.True(run.Governance!.Evaluated);
        Assert.False(run.Governance.Cleared);
        Assert.False(run.Governance.Conditions.Single(c => c.Code == "PRE-01").Passed);
        Assert.False(run.PurchaseOrderCreated);
    }

    [Fact]
    public async Task The_real_endpoint_with_a_cost_centre_still_never_approves_or_orders()
    {
        var client = Client();
        var response = await client.PostAsJsonAsync(
            "/api/procurement/runs", new { message = "I need 1 item", industryCode = "general", costCentreCode = "MFG-001" }, JsonOptions);

        var run = (await RecordedRun.WithAsync(TestSignIn.ApplicationOf(client), await response.Content.ReadFromJsonAsync<JsonElement>())).Deserialize<ProcurementRunResponse>(JsonOptions)!;
        Assert.True(run.Governance!.Evaluated);
        Assert.Equal(6, run.Governance.Conditions.Count);
        Assert.False(run.Governance.ProcurementApproved);
        Assert.False(run.PurchaseOrderCreated);
        // The supplier row is real, so INV-01 was decided from the database and not left as "no provider".
        Assert.DoesNotContain(run.Governance.Conditions.Single(c => c.Code == "INV-01").Findings, f => f.Contains("evidence_unavailable"));
    }

    // ---------- no bypass: the agent's tools can only read ----------

    [Fact]
    public void The_agents_toolbox_exposes_only_read_only_catalogue_operations()
    {
        var allowed = new HashSet<string>
        {
            "GetCategoriesAsync", "GetIndustryCatalogueAsync", "SearchProductsAsync", "GetProductDetailsAsync", "SearchSuppliersAsync", "GetSupplierDetailsAsync",
            "DescriptionOf",
        };
        var methods = typeof(CatalogueToolbox).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .ToList();

        Assert.All(methods, name => Assert.Contains(name, allowed));
    }
}
