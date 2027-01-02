using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AuditLedger.Format;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Api.Tests.Agent;
using Procurement.Core.Audit;
using Procurement.Incidents;
using Procurement.Api.Tests.Identity;

namespace Procurement.AuditTrail.Tests;

/// <summary>
/// Phase 7 through the real API host: every part of the audit trail is broken in turn and the governance answer must stay exactly the same (Q1), nothing may be called persisted
/// that is not, and no part of the running application may be able to sign, approve or repair anything.
/// </summary>
public class FailureIsolationTests
{
    private sealed class Host(TrailWorld world, bool writer = true, Action<Dictionary<string, string?>>? change = null) : WebApplicationFactory<Procurement.Api.Controllers.ProcurementRunsController>
    {
        /// <summary>Phase 10: the application needs a signed-in Requester. The client signs in through the real endpoint.</summary>
        protected override void ConfigureClient(HttpClient client)
        {
            base.ConfigureClient(client);
            Procurement.Api.Tests.Identity.TestSignIn.AsRequester(this, client);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Procurement"] = $"Data Source={Path.Combine(world.Folder, "db", "procurement.db")};Pooling=False",
                ["ConnectionStrings:GovernanceAudit"] = $"Data Source={world.DatabasePath};Pooling=False",
                ["GovernanceAudit:TotalLimit"] = "00:00:08", ["GovernanceAudit:RegisterLimit"] = "00:00:06",
            };
            if (writer)
            {
                values["GovernanceAudit:Ledger:Enabled"] = "true";
                values["GovernanceAudit:Ledger:LedgerId"] = TrailWorld.LedgerId;
                values["GovernanceAudit:Ledger:LedgerPath"] = world.LedgerPath;
                values["GovernanceAudit:Ledger:CustodyFolder"] = Path.Combine(world.Folder, "custody");
                values["GovernanceAudit:Ledger:AttemptLimit"] = "00:00:05";
                values["GovernanceAudit:Incidents:LogPath"] = world.IncidentsPath;
            }

            change?.Invoke(values);
            builder.ConfigureAppConfiguration((_, c) => c.AddInMemoryCollection(values));
            builder.ConfigureTestServices(s =>
            {
                foreach (var d in s.Where(d => d.ServiceType == typeof(IProcurementModel)).ToList())
                {
                    s.Remove(d);
                }

                s.AddSingleton<IProcurementModel>(new ScriptedModel
                {
                    Search = async (_, tools) =>
                    {
                        foreach (var category in (await tools.GetCategoriesAsync()).Data!)
                        {
                            await tools.SearchProductsAsync(categoryId: category.Id, maxResults: 25);
                        }
                    },
                    Normalize = _ => new NormalizedRequestDraft { ItemDescription = "stapler", Quantity = 1 },
                });
            });
        }
    }

    private static async Task<JsonElement> RunAsync(HttpClient client)
    {
        var response = await client.PostAsJsonAsync("/api/procurement/runs", new { message = "I need 1 item", industryCode = "general", costCentreCode = "MFG-001" });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var answer = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        return (await RecordedRun.WithAsync(TestSignIn.ApplicationOf(client), answer)).GetProperty("governance").Clone();
    }

    /// <summary>Everything governance said, without the audit object and without values that differ on every run.</summary>
    private static string Decision(JsonElement governance)
    {
        var keep = governance.EnumerateObject().Where(p => p.Name is not "audit").Select(p => p.Name + "=" + p.Value.GetRawText());
        return System.Text.RegularExpressions.Regex.Replace(string.Join("\n", keep), @"[0-9a-f]{32,64}|[0-9a-f]{8}-[0-9a-f-]{27}|\d{4}-\d\d-\d\dT[\d:.]+(Z|\+00:00)?", "*");
    }

    private static string Audit(JsonElement g, string name) => g.GetProperty("audit").GetProperty(name).ToString();

    [Fact]
    public async Task With_the_default_settings_there_is_no_writer_no_incident_file_and_the_Phase_2_answer()
    {
        await using var w = new TrailWorld(initialise: false);
        await using var host = new Host(w, writer: false);

        var g = await RunAsync(host.CreateClient());

        Assert.Equal(("Recorded", "NotAttempted", "WRT_NOT_CONFIGURED"), (Audit(g, "registerStatus"), Audit(g, "persistenceStatus"), Audit(g, "reasonCode")));
        Assert.Null(host.Services.GetService<IAuditLedgerWriter>());
        Assert.Null(host.Services.GetService<IAuditProblemSink>());
        Assert.Empty(Directory.GetFiles(Path.Combine(w.Folder, "ledger")));
    }

    [Fact]
    public async Task With_the_writer_on_a_real_request_reaches_the_ledger_and_the_answer_still_approves_nothing()
    {
        await using var w = new TrailWorld();
        await using var host = new Host(w);

        var g = await RunAsync(host.CreateClient());

        Assert.True(Audit(g, "persistenceStatus") == "Persisted", g.GetProperty("audit").GetRawText());
        Assert.Equal("PersistedCheckpointPending", Audit(g, "completenessStatus"));
        Assert.Equal(("NotVerified", "NotCheckpointed"), (Audit(g, "integrityStatus"), Audit(g, "checkpointStatus")));
        Assert.Equal(8, g.GetProperty("audit").EnumerateObject().Count());
        Assert.False(g.GetProperty("procurementApproved").GetBoolean());
        var scan = w.Scan();
        Assert.True(scan.IsClean);
        Assert.Equal(7, scan.Records.Count);
        Assert.Equal(Audit(g, "governanceDecisionId"), scan.Records[0].DecisionId);
        Assert.Equal(g.GetProperty("decision").GetString(), scan.Records[^1].Text("governanceOutcome"));
        Assert.Empty(w.Incidents().Read().Incidents);
    }

    [Theory]
    [InlineData("ledger damaged", "WRT_VERIFY_FAILED")]
    [InlineData("ledger deleted", "WRT_LEDGER_ABSENT")]
    [InlineData("quarantined", "WRT_QUARANTINED")]
    [InlineData("custody folder gone", "WRT_LOCATION_MISMATCH")]
    [InlineData("gate held", "WRT_LOCK_TIMEOUT")]
    [InlineData("bad verifier report", "WRT_PROFILE_INSUFFICIENT")]
    [InlineData("settings unusable", "WRT_SETTINGS_INVALID")]
    [InlineData("incident file unusable", null)]
    [InlineData("incident file unusable and ledger damaged", "WRT_VERIFY_FAILED")]
    public async Task Breaking_any_part_of_the_audit_trail_changes_neither_the_decision_nor_the_register(string fault, string? reason)
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        string baseline;
        await using (var good = new Host(w))
        {
            baseline = Decision(await RunAsync(good.CreateClient()));
        }

        IDisposable? held = null;
        var report = Path.Combine(w.ReportsFolder, "latest.json");
        void Damage() => w.WriteLines(w.Lines().Select((l, i) => i == 3 ? l.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 2") : l));
        switch (fault)
        {
            case "ledger damaged": Damage(); break;
            case "ledger deleted": File.Delete(w.LedgerPath); break;
            case "quarantined": w.Custody.PlaceQuarantine(new AuditLedgerWriter.QuarantineRecord(TrailWorld.LedgerId, "X", null, DateTimeOffset.UtcNow, 0, Hashing.Sha256Hex([]), false)); break;
            case "custody folder gone": Directory.Delete(Path.Combine(w.Folder, "custody"), true); break;
            case "gate held": held = DurableFile.TakeGate(w.Custody.GatePath, TimeSpan.Zero); break;
            case "bad verifier report": File.WriteAllText(report, "garbage"); break;
            case "incident file unusable": File.WriteAllText(w.IncidentsPath, "garbage"); break;
            case "incident file unusable and ledger damaged": Damage(); File.WriteAllText(w.IncidentsPath, "garbage"); break;
        }

        JsonElement g;
        await using (var host = new Host(w, change: v =>
                     {
                         v["GovernanceAudit:Ledger:VerifierReportPath"] = report;
                         if (fault == "settings unusable")
                         {
                             v["GovernanceAudit:Ledger:CustodyFolder"] = "";
                         }
                     }))
        {
            g = await RunAsync(host.CreateClient());
        }

        held?.Dispose();
        Assert.Equal(baseline, Decision(g));
        Assert.Equal(reason ?? "", Audit(g, "reasonCode"));
        if (reason is not null)
        {
            Assert.NotEqual("Persisted", Audit(g, "persistenceStatus"));
            Assert.NotEqual("PersistedCheckpointPending", Audit(g, "completenessStatus"));
        }

        Assert.Equal("Recorded", Audit(g, "registerStatus"));

        if (reason is not null && !fault.StartsWith("incident", StringComparison.Ordinal))
        {
            // The incident is written by a background worker AFTER the answer (by design), and closing a test host does not always wait for it. So wait for the line, but not for ever.
            IReadOnlyList<Incident> found = [];
            for (var i = 0; i < 300 && !found.Any(x => x.Code == reason); i++)
            {
                await Task.Delay(100);
                try
                {
                    found = w.Incidents().Read().Incidents;
                }
                catch (Exception ex) when (ex is IOException or StrictFormatException)
                {
                    // It is being written at this moment.
                }
            }

            Assert.Contains(found, i => i.Code == reason && i.State == IncidentState.Open);
        }
    }

    // ---------- who can do what ----------

    private static string[] References(System.Reflection.Assembly a) => a.GetReferencedAssemblies().Select(r => r.Name!).ToArray();

    [Fact]
    public void Each_part_knows_only_what_it_may_know()
    {
        string[] api = References(typeof(Procurement.Api.Controllers.ProcurementRunsController).Assembly), writer = References(typeof(AuditLedgerWriter.GovernanceAuditLedgerWriter).Assembly), verifier = References(typeof(AuditLedger.Verifier.VerificationRun).Assembly),
            custodian = References(typeof(AuditLedger.Custodian.CustodianService).Assembly), incidents = References(typeof(IncidentLog).Assembly), format = References(typeof(LedgerScan).Assembly), governance = References(typeof(Governance.Models.GovernanceDecision).Assembly);

        foreach (var running in new[] { api, writer, incidents, verifier, governance, References(typeof(Infrastructure.GovernanceAudit.DbGovernanceDecisionRegister).Assembly) })
        {
            Assert.DoesNotContain("AuditLedger.Signing", running); // nothing that runs by itself can sign
            Assert.DoesNotContain("AuditLedger.Custodian", running);
            Assert.DoesNotContain("Procurement.AuditOps", running);
        }

        Assert.DoesNotContain(verifier.Concat(custodian).Concat(format), n => n.StartsWith("Procurement.", StringComparison.Ordinal) || n.StartsWith("SuperSemantics", StringComparison.Ordinal) || n.Contains("Sqlite", StringComparison.Ordinal) || n.Contains("EntityFramework", StringComparison.Ordinal));
        Assert.DoesNotContain(format, n => n.StartsWith("AuditLedger", StringComparison.Ordinal));
        Assert.DoesNotContain(writer, n => n.Contains("EntityFramework", StringComparison.Ordinal) || n.Contains("AspNetCore", StringComparison.Ordinal) || n is "Procurement.Governance" or "Procurement.Infrastructure" or "Procurement.Api" or "Procurement.Incidents");
        Assert.DoesNotContain(governance, n => n.StartsWith("AuditLedger", StringComparison.Ordinal) || n.StartsWith("Procurement.", StringComparison.Ordinal) && n != "Procurement.Core");
    }

    [Fact]
    public void The_agent_cannot_reach_the_ledger_the_incidents_or_any_key()
    {
        const System.Reflection.BindingFlags all = System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Static;
        var used = typeof(Procurement.Api.Controllers.ProcurementRunsController).Assembly.GetTypes().Where(t => (t.Namespace ?? "").StartsWith("Procurement.Api.Agent", StringComparison.Ordinal))
            .SelectMany(t => t.GetConstructors(all).SelectMany(c => c.GetParameters()).Select(p => p.ParameterType).Concat(t.GetFields(all).Select(f => f.FieldType)).Concat(t.GetMethods(all).SelectMany(m => m.GetParameters()).Select(p => p.ParameterType)))
            .Select(t => t.Namespace ?? "").Distinct().ToList();

        Assert.DoesNotContain(used, n => n.StartsWith("AuditLedger", StringComparison.Ordinal) || n.StartsWith("Procurement.AuditLedgerWriter", StringComparison.Ordinal) || n.StartsWith("Procurement.Incidents", StringComparison.Ordinal));
        Assert.NotEmpty(used); // the check above is not empty by accident
    }

    [Fact]
    public void The_running_application_has_no_way_to_decide_about_an_incident_or_lift_a_quarantine()
    {
        var bytes = File.ReadAllBytes(typeof(Procurement.Api.Controllers.ProcurementRunsController).Assembly.Location);
        var names = System.Text.Encoding.UTF8.GetString(bytes);
        foreach (var forbidden in new[] { "LiftQuarantine", "StartSuccessor", "RecordVerification", "IncidentReviewRecord", "PlaceQuarantine", "ConfirmCheckpointAsync" })
        {
            Assert.DoesNotContain(forbidden, names); // a call would leave the member's name in the assembly's metadata
        }

        Assert.Contains("IncidentProblemSink", names); // the check itself works: names that ARE used are found
    }

    [Fact]
    public void No_endpoint_about_incidents_or_that_writes_a_ledger_exists()
    {
        var assembly = typeof(Procurement.Api.Controllers.ProcurementRunsController).Assembly;
        var routes = assembly.GetTypes().Where(t => t.Name.EndsWith("Controller", StringComparison.Ordinal)).Select(t => t.Name).Order().ToArray();
        // Phase 10 added accounts, sign-in and identity events. Phases 11 and 12 added orders and their evidence/report. Ledger Events adds only read routes.
        // Conversation history keeps the Requester's own chats and touches no incident and no ledger.
        Assert.Equal(
            ["AccountsController", "AssistantConversationsController", "AuthController", "CategoriesController", "ComplianceReportController", "GovernanceController", "LedgerEventsController", "OrdersController",
             "ProcurementRunsController", "ProductsController", "RecommendationsController", "SecurityEventsController", "SuppliersController"],
            routes);

        var ledgerActions = assembly.GetType("Procurement.Api.Controllers.LedgerEventsController")!
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
        Assert.Equal(["Get", "List"], ledgerActions.Select(m => m.Name).Order()); // the list and the detail of one event
        var governanceActions = assembly.GetType("Procurement.Api.Controllers.GovernanceController")!
            .GetMethods(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.DeclaredOnly);
        Assert.Equal(["Get"], governanceActions.Select(m => m.Name)); // the Governance Centre: one answer, nothing to change
        Assert.All(ledgerActions.Concat(governanceActions), m => Assert.IsType<Microsoft.AspNetCore.Mvc.HttpGetAttribute>(
            Assert.Single(m.GetCustomAttributes(typeof(Microsoft.AspNetCore.Mvc.Routing.HttpMethodAttribute), inherit: true)))); // reading only, and nothing beside it
    }
}
