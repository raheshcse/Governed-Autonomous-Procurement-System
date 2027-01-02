using System.Net;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Api.Tests.Identity;
using Procurement.Identity;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Tests.Orders;

/// <summary>
/// The real application with real governance, register, order ledger and signing key over throw-away files, and one person per role. Only the language model is replaced.
/// </summary>
internal sealed class OrderWorld : IDisposable
{
    public const string CostCentre = "MFG-001";

    private int _quantity = 10;

    public IdentityWorld App { get; }
    public Browser Requester { get; private set; } = null!;
    public Browser Approver { get; private set; } = null!;
    public Browser Auditor { get; private set; } = null!;

    private OrderWorld(IdentityWorld app) => App = app;

    public static async Task<OrderWorld> StartAsync(int quantity = 10, Action<IdentityWorld>? configure = null)
    {
        var app = new IdentityWorld();
        app.Model.Normalize = _ => new NormalizedRequestDraft { ItemDescription = "A4 copy paper", Quantity = quantity };
        app.Model.Search = async (_, tools) =>
        {
            foreach (var category in (await tools.GetCategoriesAsync()).Data ?? [])
            {
                await tools.SearchProductsAsync(categoryId: category.Id, maxResults: 25);
            }
        };
        app.Model.Select = input => new SelectionDraft
        {
            SelectedProductIds = input.Candidates.Where(c => c.Name.Contains("500 sheets", StringComparison.OrdinalIgnoreCase)).Select(c => c.Id).Take(1).ToList(),
            Rationale = "It fits.",
        };
        configure?.Invoke(app);
        var world = new OrderWorld(app) { _quantity = quantity };
        world.Requester = await app.SignedInAsync(HumanRoles.Requester, "requester@example.test", ("Manufacturing", CostCentre, null));
        world.Approver = await app.SignedInAsync(HumanRoles.Approver, "approver@example.test", ("Manufacturing", AccessGrant.Any, 1_000_000));
        world.Auditor = await app.SignedInAsync(HumanRoles.Auditor, "auditor@example.test", (AccessGrant.Any, AccessGrant.Any, null));
        return world;
    }

    public async Task<string> RecommendAsync(Browser? browser = null)
    {
        var (status, json) = await (browser ?? Requester).PostAsync("/api/procurement/runs", new { message = $"I need {_quantity} reams of A4 copy paper", industryCode = "general", costCentreCode = CostCentre });
        Assert.True(status == HttpStatusCode.OK, json.ToString());
        Assert.False(json.GetProperty("purchaseOrderCreated").GetBoolean());
        var id = json.GetProperty("recommendationId").GetString();
        Assert.True(id is not null, json.ToString());
        return id!;
    }

    public async Task<JsonElement> SubmitAsync(string? recommendationId = null)
    {
        var (status, json) = await Requester.PostAsync("/api/orders", new { recommendationId = recommendationId ?? await RecommendAsync(), purpose = "Office supplies for the quarter" });
        Assert.True(status == HttpStatusCode.OK, json.ToString());
        return json;
    }

    public static int Id(JsonElement order) => order.GetProperty("summary").GetProperty("id").GetInt32();

    public static string Status(JsonElement order) => order.GetProperty("summary").GetProperty("status").GetString()!;

    public static object Seen(JsonElement order, string? reason = null) => new
    {
        version = order.GetProperty("summary").GetProperty("version").GetInt32(),
        snapshotHash = order.GetProperty("summary").GetProperty("snapshotHash").GetString(),
        reason,
    };

    public Task<(HttpStatusCode Status, JsonElement Json)> ActAsync(Browser who, JsonElement order, string action, string? reason = null) =>
        who.PostAsync($"/api/orders/{Id(order)}/{action}", Seen(order, reason));

    public async Task<JsonElement> DoAsync(Browser who, JsonElement order, string action, string? reason = null)
    {
        var (status, json) = await ActAsync(who, order, action, reason);
        Assert.True(status == HttpStatusCode.OK, $"{action}: {(int)status} {json}");
        return json;
    }

    public static void Refused((HttpStatusCode Status, JsonElement Json) answer, HttpStatusCode status, string code)
    {
        Assert.True(answer.Status == status, $"{(int)answer.Status} {answer.Json}");
        Assert.Equal(code, answer.Json.GetProperty("code").GetString());
    }

    /// <summary>
    /// A requester is told only that it cannot be completed. The exact reason must still be recorded with the order, and the Auditor must be able to read it there.
    /// </summary>
    public async Task RefusedToRequesterAsync((HttpStatusCode Status, JsonElement Json) answer, JsonElement order, HttpStatusCode status, string recordedReason)
    {
        Refused(answer, status, "CANNOT_COMPLETE");
        Assert.DoesNotContain(recordedReason, answer.Json.ToString());
        Assert.Contains((await ReadAsync(Auditor, order)).GetProperty("history").EnumerateArray(),
            h => h.GetProperty("eventType").GetString() == "OrderActionRefused" && h.GetProperty("reasonCode").GetString() == recordedReason);
    }

    public async Task<JsonElement> ReadAsync(Browser who, JsonElement order) => (await who.GetAsync($"/api/orders/{Id(order)}")).Json;

    public async Task<JsonElement> EvidenceAsync(JsonElement order)
    {
        var (status, json) = await Auditor.GetAsync($"/api/orders/{Id(order)}/evidence");
        Assert.True(status == HttpStatusCode.OK, json.ToString());
        return json;
    }

    public Task<T> DbAsync<T>(Func<ProcurementDbContext, Task<T>> work) => App.WithAsync(s => work(s.GetRequiredService<ProcurementDbContext>()));

    /// <summary>Runs a change and saves it.</summary>
    public Task ChangeAsync(Func<ProcurementDbContext, Task> work) => DbAsync(async db =>
    {
        await work(db);
        await db.SaveChangesAsync();
        return true;
    });

    /// <summary>What someone with the database file could do, past every rule of the application.</summary>
    public void Sql(string statement)
    {
        using var connection = new SqliteConnection($"Data Source={Path.Combine(App.Folder, "procurement.db")};Pooling=False");
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = statement;
        Assert.True(command.ExecuteNonQuery() > 0, "the statement changed nothing: " + statement);
    }

    public string LedgerPath => Path.Combine(App.Folder, "procurement.order-evidence", "ledger.jsonl");

    public string CheckpointPath => Path.Combine(App.Folder, "procurement.order-checkpoint", "checkpoint.json");

    public void Dispose()
    {
        Requester?.Dispose();
        Approver?.Dispose();
        Auditor?.Dispose();
        App.Dispose();
    }
}
