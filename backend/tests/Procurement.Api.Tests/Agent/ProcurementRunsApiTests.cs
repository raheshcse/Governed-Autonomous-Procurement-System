using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;

namespace Procurement.Api.Tests.Agent;

/// <summary>Calls POST /api/procurement/runs on the real API with the model replaced by a scripted fake (no OpenAI key, no network).</summary>
public class ProcurementRunsApiTests : IClassFixture<CatalogueApiFactory>
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    private readonly CatalogueApiFactory _factory;

    public ProcurementRunsApiTests(CatalogueApiFactory factory) => _factory = factory;

    private HttpClient ClientWith(IProcurementModel model) =>
        // ConfigureTestServices runs AFTER Program.cs has registered the real services, so the fake always wins.
        _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            foreach (var d in s.Where(d => d.ServiceType == typeof(IProcurementModel)).ToList())
            {
                s.Remove(d);
            }

            s.AddSingleton<IProcurementModel>(model);
        })).CreateClient();

    // Lists every product of the first category, so the test does not depend on specific product names in the seed data.
    private static ScriptedModel ListingModel() => new()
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
    };

    private static object Body(string message = "I need 1 item", string industry = "general") => new { message, industryCode = industry };

    [Fact]
    public async Task A_valid_request_returns_a_structured_proposal_and_no_order()
    {
        var response = await ClientWith(ListingModel()).PostAsJsonAsync("/api/procurement/runs", Body(), JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var run = (await response.Content.ReadFromJsonAsync<ProcurementRunResponse>(JsonOptions))!;
        Assert.Equal(RunStatus.ProposalReady, run.Status);
        Assert.False(run.PurchaseOrderCreated);
        Assert.Contains("No purchase order", run.Notice);
        Assert.NotNull(run.Proposal);
        Assert.Equal(run.Proposal!.Recommended.UnitPriceCents * 1, run.Proposal.Recommended.TotalCents);
        Assert.NotEmpty(run.RunId);
    }

    [Fact]
    public async Task Missing_information_returns_a_clarification()
    {
        var model = new ScriptedModel { Normalize = _ => new NormalizedRequestDraft { ItemDescription = "helmets" } };
        var response = await ClientWith(model).PostAsJsonAsync("/api/procurement/runs", Body("helmets"), JsonOptions);

        var run = (await response.Content.ReadFromJsonAsync<ProcurementRunResponse>(JsonOptions))!;
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(RunStatus.ClarificationNeeded, run.Status);
        Assert.Contains(run.MissingInformation, m => m.Field == "quantity");
        Assert.Equal(0, model.SearchCalls);
    }

    [Theory]
    [InlineData("", "general")]
    [InlineData("hello", "")]
    public async Task Invalid_requests_return_a_400_problem_response(string message, string industry)
    {
        var response = await ClientWith(new ScriptedModel()).PostAsJsonAsync("/api/procurement/runs", Body(message, industry), JsonOptions);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task Overlong_messages_are_rejected()
    {
        var response = await ClientWith(new ScriptedModel()).PostAsJsonAsync("/api/procurement/runs", Body(new string('a', 2001)), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task An_unknown_industry_returns_400()
    {
        var response = await ClientWith(new ScriptedModel()).PostAsJsonAsync("/api/procurement/runs", Body(industry: "unknown"), JsonOptions);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Provider_failure_returns_a_friendly_503_without_internals()
    {
        var model = new ScriptedModel
        {
            Normalize = _ => throw new ProcurementModelException(ModelFailureKind.ProviderUnavailable, "The AI provider is unavailable right now. Please try again shortly.", new InvalidOperationException("sk-secret-in-inner-exception")),
        };
        var response = await ClientWith(model).PostAsJsonAsync("/api/procurement/runs", Body(), JsonOptions);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.DoesNotContain("sk-secret", text);
        Assert.DoesNotContain("InvalidOperationException", text);
    }

    [Fact]
    public async Task An_unconfigured_agent_returns_503_with_setup_guidance()
    {
        var model = new UnconfiguredProcurementModel("The OpenAI API key is not configured. Set it with user-secrets.");
        var response = await ClientWith(model).PostAsJsonAsync("/api/procurement/runs", Body(), JsonOptions);

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Contains("not configured", await response.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task An_unexpected_error_inside_the_workflow_is_reported_without_internals()
    {
        var model = new ScriptedModel { Normalize = _ => throw new InvalidOperationException("internal detail sk-leak") };
        var response = await ClientWith(model).PostAsJsonAsync("/api/procurement/runs", Body(), JsonOptions);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.DoesNotContain("sk-leak", text);
        Assert.DoesNotContain("internal detail", text);
    }

    private sealed class ThrowingService : IProcurementRunService
    {
        public Task<ProcurementRunResponse> RunAsync(ProcurementRunRequest request, CancellationToken cancellationToken) =>
            throw new InvalidOperationException("internal detail sk-leak");
    }

    [Fact]
    public async Task An_unhandled_exception_returns_a_generic_500_problem_response()
    {
        var client = _factory.WithWebHostBuilder(b => b.ConfigureTestServices(s => s.AddScoped<IProcurementRunService, ThrowingService>())).CreateClient();
        var response = await client.PostAsJsonAsync("/api/procurement/runs", Body(), JsonOptions);
        var text = await response.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain("sk-leak", text);
        Assert.DoesNotContain("internal detail", text);
    }

    [Fact]
    public async Task Existing_catalogue_endpoints_still_work()
    {
        var client = ClientWith(new ScriptedModel());
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/categories")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/products")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/suppliers")).StatusCode);
    }
}
