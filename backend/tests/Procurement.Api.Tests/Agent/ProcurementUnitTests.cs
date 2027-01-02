using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Core.Domain.Enums;
using Procurement.Infrastructure.Seeding;

namespace Procurement.Api.Tests.Agent;

public class ProcurementUnitTests
{
    private static ProductSummary Product(int id = 1, string status = "Approved", long price = 1000, bool tracks = true, int? stock = 100, bool active = true, string currency = "NZD") =>
        new(id, $"SKU-{id}", $"Item {id}", 1, "Safety & PPE", 1, "Northwind Safety Supplies", status, "each", price, currency, tracks, stock, active);

    private static NormalizedRequest Request(int? qty = 10, long? budget = null, string? currency = null, string? deadline = null) =>
        NormalizedRequest.Empty with { ItemDescription = "item", Quantity = qty, BudgetCents = budget, Currency = currency, Deadline = deadline };

    // ---- normalisation

    [Fact]
    public void Normaliser_converts_budget_to_cents_and_cleans_currency()
    {
        var result = RequestNormalizer.FromDraft(new NormalizedRequestDraft { ItemDescription = " helmets ", Quantity = 5, BudgetAmount = 3000.5m, Currency = "nzd" });

        Assert.Equal("helmets", result.ItemDescription);
        Assert.Equal(300050, result.BudgetCents);
        Assert.Equal("NZD", result.Currency);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-4)]
    [InlineData(5_000_000)]
    public void Normaliser_rejects_impossible_quantities(int quantity)
    {
        var result = RequestNormalizer.FromDraft(new NormalizedRequestDraft { ItemDescription = "x", Quantity = quantity });
        Assert.Null(result.Quantity);
    }

    [Fact]
    public void Normaliser_does_not_invent_values_and_keeps_earlier_answers()
    {
        var previous = Request(qty: 12) with { DeliveryLocation = "Auckland" };
        var result = RequestNormalizer.FromDraft(new NormalizedRequestDraft { ItemDescription = "gloves", Currency = "not a currency" }, previous);

        Assert.Equal(12, result.Quantity);
        Assert.Equal("Auckland", result.DeliveryLocation);
        Assert.Null(result.Currency);
        Assert.Null(result.BudgetCents);
    }

    [Fact]
    public void Missing_information_asks_only_for_what_is_absent()
    {
        Assert.Equal(new[] { "item", "quantity" }, MissingInformationDetector.Detect(NormalizedRequest.Empty).Select(m => m.Field));
        Assert.Empty(MissingInformationDetector.Detect(Request()));
        Assert.Single(MissingInformationDetector.Detect(Request(budget: 1000)), m => m.Field == "budget_currency");
    }

    // ---- calculations and validation

    [Fact]
    public void Total_is_unit_price_times_quantity_calculated_by_the_backend()
    {
        var offer = ProposalValidator.Evaluate(Product(price: 1999), Request(qty: 3));
        Assert.Equal(5997, offer.TotalCents);
        Assert.True(offer.PassedValidation);
    }

    [Fact]
    public void Overflowing_totals_fail_instead_of_wrapping()
    {
        var offer = ProposalValidator.Evaluate(Product(price: long.MaxValue / 2), Request(qty: 5));
        Assert.False(offer.PassedValidation);
        Assert.Null(offer.TotalCents);
    }

    [Theory]
    [InlineData("Pending")]
    [InlineData("Suspended")]
    [InlineData("Blocked")]
    [InlineData("SomethingNew")]
    public void Only_approved_suppliers_are_eligible(string status)
    {
        var offer = ProposalValidator.Evaluate(Product(status: status), Request());
        Assert.False(offer.PassedValidation);
        Assert.Contains(offer.Checks, c => c.Code == "supplier_eligible" && c.Status == ValidationStatus.Failed);
    }

    [Fact]
    public void Approved_supplier_passes()
    {
        Assert.True(ProposalValidator.Evaluate(Product(status: "Approved"), Request()).PassedValidation);
        Assert.Equal(SupplierComplianceStatus.Approved, ProposalValidator.Evaluate(Product(), Request()).SupplierStatus);
    }

    [Fact]
    public void Budget_is_checked_and_unknown_currency_is_not_a_pass()
    {
        Assert.True(ProposalValidator.Evaluate(Product(price: 100), Request(qty: 10, budget: 1000, currency: "NZD")).PassedValidation);
        Assert.False(ProposalValidator.Evaluate(Product(price: 101), Request(qty: 10, budget: 1000, currency: "NZD")).PassedValidation);

        var usd = ProposalValidator.Evaluate(Product(price: 1), Request(qty: 1, budget: 1000, currency: "USD"));
        Assert.Contains(usd.Checks, c => c.Code == "budget" && c.Status == ValidationStatus.Unknown);
    }

    [Fact]
    public void Stock_shortage_fails_and_untracked_stock_is_unknown()
    {
        Assert.False(ProposalValidator.Evaluate(Product(stock: 3), Request(qty: 10)).PassedValidation);

        var untracked = ProposalValidator.Evaluate(Product(tracks: false, stock: null), Request());
        Assert.True(untracked.PassedValidation);
        Assert.Contains(untracked.Checks, c => c.Code == "stock" && c.Status == ValidationStatus.Unknown);
    }

    [Fact]
    public void Inactive_products_fail_and_deadlines_are_marked_unknown_not_invented()
    {
        Assert.False(ProposalValidator.Evaluate(Product(active: false), Request()).PassedValidation);
        var withDeadline = ProposalValidator.Evaluate(Product(), Request(deadline: "Friday"));
        Assert.Contains(withDeadline.Checks, c => c.Code == "delivery_time" && c.Status == ValidationStatus.Unknown);
    }

    // ---- proposal construction

    [Fact]
    public void Proposal_uses_only_passing_offers_and_lists_unknowns()
    {
        var good = ProposalValidator.Evaluate(Product(1), Request());
        var bad = ProposalValidator.Evaluate(Product(2, status: "Blocked"), Request());

        var proposal = ProposalBuilder.Build(new[] { bad, good }, "  Because.  ");

        Assert.Equal(1, proposal!.Recommended.ProductId);
        Assert.Empty(proposal.Alternatives);
        Assert.Equal("Because.", proposal.Explanation);
        Assert.Contains(proposal.Unknowns, u => u.Contains("Delivery times"));
        Assert.Null(ProposalBuilder.Build(new[] { bad }, null));
    }

    // ---- grounding (rules the prompt only asks for, enforced in code)

    [Theory]
    [InlineData("I need 40 helmets", 40)]
    [InlineData("need 1,000 gloves", 1000)]
    [InlineData("about 2.5k units", 2500)]
    [InlineData("twenty five boxes", 25)]
    [InlineData("two dozen bottles", 24)]
    [InlineData("a dozen masks", 12)]
    [InlineData("five hundred pens", 500)]
    public void Numbers_the_user_wrote_are_recognised(string message, int expected) =>
        Assert.Contains(expected, RequestGrounding.NumbersIn(message));

    [Fact]
    public void A_quantity_or_budget_not_in_the_message_is_dropped_with_a_note()
    {
        var draft = new NormalizedRequestDraft { ItemDescription = "x", Quantity = 7, BudgetAmount = 500m };

        var grounded = RequestGrounding.Apply(draft, "I need 40 helmets", out var notes);

        Assert.Null(grounded.Quantity);
        Assert.Null(grounded.BudgetAmount);
        Assert.Equal(2, notes.Count);
    }

    [Fact]
    public void Numbers_that_are_in_the_message_are_kept()
    {
        var draft = new NormalizedRequestDraft { Quantity = 40, BudgetAmount = 3000m };

        var grounded = RequestGrounding.Apply(draft, "40 helmets for $3,000", out var notes);

        Assert.Equal(40, grounded.Quantity);
        Assert.Equal(3000m, grounded.BudgetAmount);
        Assert.Empty(notes);
    }

    // ---- configuration

    [Fact]
    public void Configuration_reports_a_helpful_error_without_the_key()
    {
        var options = new ProcurementAgentOptions();
        var problem = ProcurementAgentConfiguration.Validate(options, null);
        Assert.Contains("user-secrets", problem);
        Assert.Contains("OPENAI_API_KEY", problem);

        Assert.Null(ProcurementAgentConfiguration.Validate(options, "sk-test-value"));
        Assert.Contains("not supported", ProcurementAgentConfiguration.Validate(new ProcurementAgentOptions { Provider = "Other" }, "k"));
        Assert.Contains("No model", ProcurementAgentConfiguration.Validate(new ProcurementAgentOptions { Model = " " }, "k"));
        Assert.NotNull(ProcurementAgentConfiguration.Validate(new ProcurementAgentOptions { MaxRetries = 99 }, "k"));
    }

    [Fact]
    public void User_secret_precedes_configured_and_environment_fallback_keys()
    {
        Assert.Equal("from-config", ProcurementAgentConfiguration.ResolveApiKey(new ProcurementAgentOptions { ApiKey = "from-config" }, _ => "from-env"));
        Assert.Equal("from-secret", ProcurementAgentConfiguration.ResolveApiKey(new ProcurementAgentOptions { ApiKey = "from-config" }, _ => "from-env", "from-secret"));
        Assert.Equal("from-env", ProcurementAgentConfiguration.ResolveApiKey(new ProcurementAgentOptions(), _ => "from-env"));
        Assert.Equal("from-env", ProcurementAgentConfiguration.ResolveApiKey(new ProcurementAgentOptions { ApiKey = " " }, _ => "from-env"));
    }

    [Fact]
    public void Registration_binds_the_openai_model_and_initializes_the_client_without_a_network_call()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ProcurementAgent:Provider"] = "OpenAI",
            ["ProcurementAgent:Model"] = "gpt-5.4-mini",
            ["ProcurementAgent:ApiKey"] = "unit-test-only-key",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddProcurementAgent(configuration);

        using var provider = services.BuildServiceProvider();
        var model = provider.GetRequiredService<IProcurementModel>();
        var options = provider.GetRequiredService<ProcurementAgentOptions>();

        Assert.IsType<MafProcurementModel>(model);
        Assert.Null(model.ConfigurationProblem);
        Assert.Equal("gpt-5.4-mini", options.Model);
        Assert.Null(options.ApiKey); // the key is not retained on the options object
    }

    [Fact]
    public void Api_project_has_user_secrets_and_a_development_launch_profile_without_a_secret_in_source_configuration()
    {
        var apiDirectory = AgentSource.ApiProjectDirectory();
        var project = File.ReadAllText(Path.Combine(apiDirectory, "Procurement.Api.csproj"));
        var settings = File.ReadAllText(Path.Combine(apiDirectory, "appsettings.json"));
        var launchSettings = File.ReadAllText(Path.Combine(apiDirectory, "Properties", "launchSettings.json"));

        Assert.Contains("<UserSecretsId>", project, StringComparison.Ordinal);
        Assert.DoesNotContain("ApiKey", settings, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sk-", settings, StringComparison.Ordinal);
        Assert.Contains("\"ASPNETCORE_ENVIRONMENT\": \"Development\"", launchSettings, StringComparison.Ordinal);
    }

    [Fact]
    public void Appsettings_contains_no_api_key()
    {
        var text = File.ReadAllText(AgentSource.FindFile("appsettings.json"));
        Assert.DoesNotContain("ApiKey", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("sk-", text);
    }
}

/// <summary>Finds files of the API project from the test output folder.</summary>
public static class AgentSource
{
    public static string ApiProjectDirectory()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "backend", "src", "Procurement.Api");
            if (Directory.Exists(candidate))
            {
                return candidate;
            }

            dir = dir.Parent;
        }

        throw new DirectoryNotFoundException("Could not find backend/src/Procurement.Api above the test output folder.");
    }

    public static string FindFile(string name) => Path.Combine(ApiProjectDirectory(), name);
}
