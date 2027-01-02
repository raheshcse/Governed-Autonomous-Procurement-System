using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Procurement.Api.Agent;
using Procurement.Api.Tests.Agent;
using Procurement.Api.Tests.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.AuditTrail.Tests;

/// <summary>
/// The real application over the throw-away files of a <see cref="TrailWorld"/>: real start-up, real sample catalogue, real governance, register, ledger writer and incident log. Only the language
/// model is replaced. It can be stopped and started again over the same files. Every log line is kept, so tests can check what an operator would see.
/// </summary>
internal sealed class GovernedHost(TrailWorld world, bool writer = true, Action<Dictionary<string, string?>>? settings = null, Action<IServiceCollection>? services = null, IProcurementModel? model = null)
    : WebApplicationFactory<Procurement.Api.Controllers.ProcurementRunsController>
{
    public const string Paper = "A4 copy paper";
    public static readonly TimeSpan Generous = TimeSpan.FromSeconds(100);

    public ConcurrentQueue<LogLine> Logs { get; } = new();

    public string EnvironmentName { get; init; } = "Testing";

    public static string ProcurementPath(TrailWorld world) => Path.Combine(world.Folder, "db", "procurement.db");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(EnvironmentName);
        var values = new Dictionary<string, string?>
        {
            ["ConnectionStrings:Procurement"] = $"Data Source={ProcurementPath(world)};Pooling=False", ["ConnectionStrings:GovernanceAudit"] = $"Data Source={world.DatabasePath};Pooling=False",
            // Generous, so that a slow machine does not turn a logic test into a timing test.
            ["GovernanceAudit:TotalLimit"] = "00:00:10", ["GovernanceAudit:RegisterLimit"] = "00:00:08",
        };
        if (writer)
        {
            values["GovernanceAudit:Ledger:Enabled"] = "true";
            values["GovernanceAudit:Ledger:LedgerId"] = world.Custody.Identity()?.LedgerId;
            values["GovernanceAudit:Ledger:LedgerPath"] = world.Custody.Identity()?.LedgerPath;
            values["GovernanceAudit:Ledger:CustodyFolder"] = Path.Combine(world.Folder, "custody");
            values["GovernanceAudit:Ledger:AttemptLimit"] = "00:00:08";
            values["GovernanceAudit:Ledger:VerifierReportPath"] = Path.Combine(world.ReportsFolder, "latest.json");
            values["GovernanceAudit:Incidents:LogPath"] = world.IncidentsPath;
        }

        settings?.Invoke(values);
        foreach (var (key, value) in values)
        {
            builder.UseSetting(key, value); // also seen by code that reads settings while the application is being built
        }

        builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(values));
        builder.ConfigureLogging(l => l.AddProvider(new Collector(Logs)));
        builder.ConfigureTestServices(s =>
        {
            foreach (var d in s.Where(d => d.ServiceType == typeof(IProcurementModel)).ToList())
            {
                s.Remove(d);
            }

            s.AddSingleton(model ?? Script(Paper, 10));
            services?.Invoke(s);
        });
    }

    /// <summary>Phase 10: the application needs a signed-in Requester. The client signs in through the real endpoint.</summary>
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        TestSignIn.AsRequester(this, client);
    }

    /// <summary>A model that asks for this item, looks at the whole catalogue and picks the first candidate whose name contains <paramref name="pick"/>.</summary>
    public static ScriptedModel Script(string? item, int? quantity, string pick = "500 sheets") => new()
    {
        Normalize = _ => new NormalizedRequestDraft { ItemDescription = item, Quantity = quantity },
        Search = async (_, tools) =>
        {
            foreach (var category in (await tools.GetCategoriesAsync()).Data ?? []) // null once the tool budget of the run is used up
            {
                await tools.SearchProductsAsync(categoryId: category.Id, maxResults: 25);
            }
        },
        Select = input => new SelectionDraft { SelectedProductIds = input.Candidates.Where(c => c.Name.Contains(pick, StringComparison.OrdinalIgnoreCase)).Select(c => c.Id).Take(1).ToList(), Rationale = "It fits." },
    };

    public static object Body(string message = "I need 10 reams of A4 copy paper", string? costCentre = "MFG-001", string industry = "general") => new { message, industryCode = industry, costCentreCode = costCentre };

    public async Task<(HttpStatusCode Status, JsonElement Json, string Text)> PostAsync(object? body = null)
    {
        using var client = CreateClient();
        client.Timeout = Generous;
        var response = await client.PostAsJsonAsync("/api/procurement/runs", body ?? Body());
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length > 0 ? await RecordedRun.WithAsync(Services, JsonDocument.Parse(text).RootElement.Clone()) : default, text);
    }

    public async Task<Governed> RunAsync(object? body = null)
    {
        var (status, json, text) = await PostAsync(body);
        Assert.True(status == HttpStatusCode.OK, text);
        return new Governed(json);
    }

    public async Task ChangeDataAsync(Func<ProcurementDbContext, Task> change)
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
        await change(db);
        await db.SaveChangesAsync();
    }

    /// <summary>Everything an order, an approval or a payment would leave behind. Must always be empty.</summary>
    public async Task<string> OrderTracesAsync()
    {
        using var scope = Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
        return $"orders={await db.Orders.CountAsync()} lines={await db.Set<Core.Domain.Entities.OrderLine>().CountAsync()} approvals={await db.ApprovalRecords.CountAsync()} executions={await db.SimulatedExecutions.CountAsync()} linkedCommitments={await db.BudgetCommitments.CountAsync(c => c.OrderId != null)}";
    }

    public const string NoTraces = "orders=0 lines=0 approvals=0 executions=0 linkedCommitments=0";

    internal sealed record LogLine(LogLevel Level, EventId Event, string Category, string Text, IReadOnlyDictionary<string, object?> Fields);

    private sealed class Collector(ConcurrentQueue<LogLine> lines) : ILoggerProvider
    {
        public ILogger CreateLogger(string category) => new One(lines, category);

        public void Dispose()
        {
        }

        private sealed class One(ConcurrentQueue<LogLine> lines, string category) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

            public bool IsEnabled(LogLevel level) => true;

            public void Log<TState>(LogLevel level, EventId id, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
                lines.Enqueue(new(level, id, category, formatter(state, exception) + (exception is null ? "" : "\n" + exception),
                    (state as IEnumerable<KeyValuePair<string, object?>>)?.GroupBy(p => p.Key).ToDictionary(g => g.Key, g => g.First().Value) ?? []));
        }
    }
}

/// <summary>One answer of the application, with short names for what the tests look at.</summary>
internal sealed class Governed(JsonElement json)
{
    public JsonElement Json => json;

    public JsonElement Governance => json.GetProperty("governance");

    public string Decision => Governance.GetProperty("decision").GetString()!;

    public bool Cleared => Governance.GetProperty("cleared").GetBoolean();

    public bool AnythingApproved => Governance.GetProperty("procurementApproved").GetBoolean() || json.GetProperty("purchaseOrderCreated").GetBoolean();

    public string[] Failed => Governance.GetProperty("conditions").EnumerateArray().Where(c => !c.GetProperty("passed").GetBoolean()).Select(c => c.GetProperty("code").GetString()!).ToArray();

    public string Outcome(string code) => Governance.GetProperty("conditions").EnumerateArray().Single(c => c.GetProperty("code").GetString() == code).GetProperty("outcome").GetString()!;

    public string Audit(string name) => Governance.GetProperty("audit").GetProperty(name).ToString();

    public string DecisionId => Audit("governanceDecisionId");

    public string Persistence => Audit("persistenceStatus");
}
