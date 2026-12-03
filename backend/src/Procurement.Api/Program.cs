using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Procurement.Api.Agent;
using Procurement.Api.Catalogue;
using Procurement.Infrastructure.Persistence;
using Procurement.Infrastructure.Seeding;

var builder = WebApplication.CreateBuilder(args);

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

// Phase 5: procurement agent (Microsoft Agent Framework). The OpenAI key comes only from user secrets or environment variables.
builder.Services.AddProcurementAgent(builder.Configuration);
builder.Services.AddProblemDetails();

builder.Services
    .AddControllers()
    .AddJsonOptions(options =>
        // Send enums as readable text ("Approved") instead of numbers.
        options.JsonSerializerOptions.Converters.Add(new JsonStringEnumConverter()));

var app = builder.Build();

// Unexpected errors become a plain problem response with no exception details.
app.UseExceptionHandler();

if (app.Services.GetRequiredService<IProcurementModel>().ConfigurationProblem is { } agentProblem)
{
    app.Logger.LogWarning("Procurement agent is not configured: {Problem}", agentProblem);
}

await app.InitialiseDatabaseAsync();

app.MapControllers();

app.Run();

// Makes the Program class visible to the API test project (WebApplicationFactory<Program>).
public partial class Program;
