using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Procurement.Api.Agent;
using Procurement.Api.Catalogue;
using Procurement.Api.Conversations;
using Procurement.Api.GovernanceAudit;
using Procurement.Api.GovernanceAdapters;
using Procurement.Api.Identity;
using Procurement.Api.Operations;
using Procurement.Api.Orders;
using Procurement.Governance.Execution;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.Budget;
using Procurement.Infrastructure.Persistence;
using Procurement.Infrastructure.Stock;
using Procurement.Infrastructure.Seeding;

var builder = WebApplication.CreateBuilder(args);

// SQLite works synchronously: a request holds its worker thread while it waits for the disk. .NET starts with one thread per processor and then adds only one or two in a second,
// so a burst of requests would wait for threads, not for the work, and an audit answer could come after its time limit. This only allows more threads sooner; it reserves none.
ThreadPool.GetMinThreads(out var workers, out var completionPorts);
ThreadPool.SetMinThreads(Math.Max(workers, 64), completionPorts);

// Where the SQLite file lives: a "Procurement" connection string if one is configured,
// otherwise backend/data/procurement.db (see DatabasePathResolver).
// The configuration is read lazily (inside the lambda) so tests can point the API at a temporary database.
builder.Services.AddDbContext<ProcurementDbContext>((services, options) =>
{
    var connectionString = services.GetRequiredService<IConfiguration>().GetConnectionString("Procurement")
        ?? $"Data Source={DatabasePathResolver.ResolveDefaultDatabasePath()}";
    options.UseSqlite(connectionString);
});

builder.Services.AddScoped<ICatalogueQueries, CatalogueQueries>();
builder.Services.AddScoped<CatalogueSeeder>();
builder.Services.AddScoped<BudgetSeeder>();
builder.Services.AddScoped<StockReservationSeeder>();
builder.Services.AddScoped<IConversationHistoryService, ConversationHistoryService>();

// Phase 6.3: the database-backed budget evidence provider. Governance owns the interface; Infrastructure implements it.
builder.Services.TryAddSingleton<IGovernanceClock, SystemGovernanceClock>();
builder.Services.AddScoped<BudgetEvaluationScope>();
builder.Services.TryAddScoped<IBudgetEvidenceProvider, DbBudgetEvidenceProvider>();

// Phase 6.4: the database-backed stock and reservation evidence provider (same pattern, same lifetime as the DbContext).
builder.Services.TryAddScoped<IStockEvidenceProvider, DbStockEvidenceProvider>();

// Phase 6.5: the activated VSL procurement specification and the service that evaluates proposals through it (no endpoint).
builder.Services.AddProcurementGovernance(builder.Configuration);

// Phase 2: the governance decision register (its own SQLite file) and the audit recorder. The ledger writer (Phase 3) and incidents (Phase 7) are off by default.
builder.Services.AddGovernanceAudit(builder.Configuration);

// Phase 5: procurement agent (Microsoft Agent Framework). The OpenAI key comes only from user secrets or environment variables.
builder.Services.AddProcurementAgent(builder.Configuration, builder.Environment);
builder.Services.AddProblemDetails();

// Phase 10: human accounts, sessions, roles and scopes. Registered after the agent, because it keeps each person's half-finished requests apart.
builder.Services.AddHumanSessions();
builder.Services.AddScoped<CostCentreDirectory>();

// Phases 11 and 12: orders, human approval, simulated execution, evidence and reports.
builder.Services.AddOrderWorkflow();

// Phase 9: health checks for operators. They read only.
builder.Services.AddOperationalHealth();

builder.Services
    .AddControllers()
    .AddJsonOptions(options =>
        // Send enums as readable text ("Approved") instead of numbers.
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

// Phase 9: names settings that are only meant for development, or refuses to start if that is asked for.
ProductionSettings.Check(app.Configuration, app.Environment, app.Logger);

// Unexpected errors become a plain problem response with no exception details. A request that the web server refuses (for example: too large) is the caller's mistake, not ours.
app.UseExceptionHandler(new ExceptionHandlerOptions { StatusCodeSelector = ex => ex is BadHttpRequestException refused ? refused.StatusCode : StatusCodes.Status500InternalServerError });

if (app.Services.GetRequiredService<IProcurementModel>().ConfigurationProblem is { } agentProblem)
{
    app.Logger.LogWarning("Procurement agent is not configured: {Problem}", agentProblem);
}

await app.InitialiseDatabaseAsync();
await app.InitialiseGovernanceAuditDatabaseAsync();
await app.InitialiseIdentityDatabaseAsync();

app.UseHumanSessions();

app.MapControllers();
app.MapOperationalHealth();

app.Run();

// Makes the Program class visible to the API test project (WebApplicationFactory<Program>).
public partial class Program;
