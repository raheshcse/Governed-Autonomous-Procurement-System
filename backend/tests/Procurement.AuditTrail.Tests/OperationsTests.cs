using System.Net;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Procurement.Api.Agent;
using Procurement.Api.Operations;
using Procurement.AuditLedgerWriter;
using AuditLedger.Format;

namespace Procurement.AuditTrail.Tests;

/// <summary>Phase 9: health checks, the structured operational log and the settings check, through the real application.</summary>
public class OperationsTests
{
    private static async Task<(HttpStatusCode Http, string Status, Dictionary<string, string> Checks, string Text)> HealthAsync(GovernedHost host, string path = OperationalHealth.ReadyPath)
    {
        using var client = host.Server.CreateClient(); // without a login, as monitoring has none
        var response = await client.GetAsync(path);
        var text = await response.Content.ReadAsStringAsync();
        var json = JsonDocument.Parse(text).RootElement;
        return (response.StatusCode, json.GetProperty("status").GetString()!, json.GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!, c => $"{c.GetProperty("status").GetString()} {c.GetProperty("code").GetString()}"), text);
    }

    [Fact]
    public async Task A_sound_system_is_ready_and_the_checks_change_nothing()
    {
        await using var w = new TrailWorld();
        await using var host = new GovernedHost(w);
        await host.RunAsync();
        var (ledger, custody) = (w.LedgerBytes, Directory.GetFiles(Path.Combine(w.Folder, "custody")).Order().Select(f => (f, File.ReadAllText(f))).ToArray());

        for (var i = 0; i < 5; i++)
        {
            var (http, status, checks, _) = await HealthAsync(host);
            Assert.Equal((HttpStatusCode.OK, "Healthy"), (http, status));
            Assert.Equal(["audit-incidents", "audit-ledger", "audit-register", "governance-specification", "identity-database", "order-evidence", "procurement-agent", "procurement-database"], checks.Keys.Order());
            Assert.All(checks.Values, v => Assert.Equal("Healthy OK", v));
        }

        Assert.Equal(ledger, w.LedgerBytes);
        Assert.Equal(custody, Directory.GetFiles(Path.Combine(w.Folder, "custody")).Order().Select(f => (f, File.ReadAllText(f))).ToArray());
        Assert.Single(await w.Register().ListAsync(CancellationToken.None));
    }

    [Theory]
    [InlineData("quarantine", "audit-ledger", "Degraded WRT_QUARANTINED")]
    [InlineData("quarantine unreadable", "audit-ledger", "Degraded WRT_QUARANTINED")]
    [InlineData("ledger gone", "audit-ledger", "Degraded WRT_LEDGER_ABSENT")]
    [InlineData("identity gone", "audit-ledger", "Degraded WRT_LOCATION_MISMATCH")]
    [InlineData("ledger nearly full", "audit-ledger", "Degraded LEDGER_NEARLY_FULL")]
    [InlineData("register gone", "audit-register", "Degraded REG_UNAVAILABLE")]
    [InlineData("register broken", "audit-register", "Degraded CHECK_FAILED")]
    [InlineData("incident log unusable", "audit-incidents", "Degraded INCIDENT_LOG_UNAVAILABLE")]
    [InlineData("other ledger path in the settings", "audit-ledger", "Degraded WRT_LOCATION_MISMATCH")]
    [InlineData("register not upgraded", "audit-register", "Degraded REG_SCHEMA_NOT_CURRENT")]
    [InlineData("catalogue gone", "procurement-database", "Unhealthy DB_UNAVAILABLE")]
    public async Task Each_problem_is_named_by_its_own_check_without_any_detail(string problem, string check, string expected)
    {
        await using var w = new TrailWorld();
        await using var host = new GovernedHost(w);
        await host.RunAsync();
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        switch (problem)
        {
            case "quarantine": w.Custody.QuarantineByHand("TEST_STOP", DateTimeOffset.UtcNow); break;
            case "quarantine unreadable": File.WriteAllText(w.Custody.QuarantinePath, "x"); break;
            case "ledger gone": File.Delete(w.LedgerPath); break;
            case "identity gone": File.Delete(w.Custody.IdentityPath); break;
            case "ledger nearly full": using (var f = new FileStream(w.LedgerPath, FileMode.Open)) { f.SetLength(AuditLedgerCheck.NearlyFull); } break;
            case "register gone": DeleteDatabase(w.DatabasePath); break;
            case "register broken": DeleteDatabase(w.DatabasePath); File.WriteAllText(w.DatabasePath, new string('x', 5000)); break;
            case "incident log unusable":
                File.WriteAllText(w.IncidentsPath, "garbage");
                File.Delete(w.LedgerPath); // the next request has a problem to report
                await host.RunAsync();
                for (var i = 0; i < 100 && !(await HealthAsync(host)).Text.Contains("INCIDENT_LOG_UNAVAILABLE", StringComparison.Ordinal); i++)
                {
                    await Task.Delay(50);
                }

                break;
            case "other ledger path in the settings": File.WriteAllText(w.Custody.IdentityPath, File.ReadAllText(w.Custody.IdentityPath).Replace("audit.jsonl", "other.jsonl", StringComparison.Ordinal)); break;
            case "register not upgraded":
                DeleteDatabase(w.DatabasePath);
                using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={w.DatabasePath};Pooling=False"))
                {
                    c.Open();
                    using var command = c.CreateCommand();
                    command.CommandText = "CREATE TABLE x (y INTEGER)";
                    command.ExecuteNonQuery();
                }

                break;
            case "catalogue gone": DeleteDatabase(GovernedHost.ProcurementPath(w)); break;
        }

        var (http, status, checks, text) = await HealthAsync(host);

        Assert.Equal(expected, checks[check]);
        Assert.Equal(expected.Split(' ')[0], status);
        Assert.Equal(expected.StartsWith("Unhealthy", StringComparison.Ordinal) ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK, http);
        Assert.DoesNotContain(w.Folder, text);
        Assert.DoesNotContain("Exception", text);
        Assert.Equal((HttpStatusCode.OK, "Healthy"), await LiveAsync(host)); // the process itself is fine
        if (problem is "register gone" or "catalogue gone")
        {
            Assert.False(File.Exists(problem == "register gone" ? w.DatabasePath : GovernedHost.ProcurementPath(w))); // a check must not create an empty database
        }
    }

    private static async Task<(HttpStatusCode, string)> LiveAsync(GovernedHost host)
    {
        var (http, status, checks, _) = await HealthAsync(host, OperationalHealth.LivePath);
        Assert.Empty(checks);
        return (http, status);
    }

    private static void DeleteDatabase(string path)
    {
        foreach (var f in new[] { path, path + "-wal", path + "-shm" })
        {
            File.Delete(f);
        }
    }

    [Fact]
    public async Task Turned_off_parts_and_a_missing_key_are_said_as_they_are()
    {
        await using var w = new TrailWorld(initialise: false);
        await using var host = new GovernedHost(w, writer: false, model: new Api.Tests.Agent.ScriptedModel { ConfigurationProblem = "No key." });

        var (http, status, checks, _) = await HealthAsync(host);

        Assert.Equal((HttpStatusCode.OK, "Degraded"), (http, status));
        Assert.Equal(("Healthy LEDGER_WRITER_OFF", "Healthy INCIDENT_LOG_OFF", "Degraded AGENT_NOT_CONFIGURED"), (checks["audit-ledger"], checks["audit-incidents"], checks["procurement-agent"]));
    }

    [Fact]
    public async Task The_schema_check_notices_a_database_that_was_not_upgraded()
    {
        await using var w = new TrailWorld();
        await using var host = new GovernedHost(w, settings: v =>
        {
            v["Startup:ApplyMigrations"] = "false";
            v["Startup:SeedSampleData"] = "false";
        });
        using (var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={GovernedHost.ProcurementPath(w)};Pooling=False"))
        {
            c.Open(); // an empty database
            using var command = c.CreateCommand();
            command.CommandText = "CREATE TABLE x (y INTEGER)";
            command.ExecuteNonQuery();
        }

        Assert.Equal("Unhealthy DB_SCHEMA_NOT_CURRENT", (await HealthAsync(host)).Checks["procurement-database"]);
    }

    // ---------- log ----------

    [Fact]
    public async Task The_log_tells_what_happened_but_never_what_was_asked_or_bought()
    {
        await using var w = new TrailWorld();
        const string marker = "Zebra-Marker-77";
        var model = GovernedHost.Script(GovernedHost.Paper, 10);
        model.Normalize = _ => new NormalizedRequestDraft { ItemDescription = GovernedHost.Paper, Quantity = 10, Specifications = [marker], DeliveryLocation = marker };
        await using var host = new GovernedHost(w, model: model);

        var answer = await host.RunAsync(GovernedHost.Body($"I need 10 reams of A4 copy paper for {marker}, call Jo on 021 555 0199", costCentre: "SECRET-CC-9"));
        w.Custody.QuarantineByHand("TEST_STOP", DateTimeOffset.UtcNow);
        var stopped = await host.RunAsync();

        var ours = host.Logs.Where(l => l.Level >= LogLevel.Information).ToList();
        var decided = Assert.Single(ours, l => l.Event.Id == 9001 && Equals(l.Fields["DecisionId"], answer.DecisionId));
        Assert.Equal((answer.Decision, "Recorded", "Persisted", "NONE"), (decided.Fields["Outcome"], decided.Fields["RegisterStatus"]!.ToString(), decided.Fields["PersistenceStatus"]!.ToString(), decided.Fields["ReasonCode"]));
        Assert.Equal(string.Join(',', answer.Failed), decided.Fields["FailedConditions"]);
        Assert.True((long)decided.Fields["ElapsedMs"]! >= 0);
        Assert.DoesNotContain(ours, l => l.Event.Id == 9002 && Equals(l.Fields["DecisionId"], answer.DecisionId));
        var problem = Assert.Single(ours, l => l.Event.Id == 9002 && Equals(l.Fields["DecisionId"], stopped.DecisionId));
        Assert.Equal((LogLevel.Warning, "WRT_QUARANTINED"), (problem.Level, problem.Fields["ReasonCode"]));

        foreach (var secret in new[] { marker, "021 555", "SECRET-CC-9", "Paperlux", "Pacific Office", "OFF-PAPER" })
        {
            Assert.DoesNotContain(ours, l => l.Text.Contains(secret, StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public async Task With_the_writer_off_a_normal_decision_raises_no_audit_warning()
    {
        await using var w = new TrailWorld(initialise: false);
        await using var host = new GovernedHost(w, writer: false);

        await host.RunAsync();

        Assert.Single(host.Logs, l => l.Event.Id == 9001);
        Assert.DoesNotContain(host.Logs, l => l.Event.Id is 9002 or 9003);
    }

    // ---------- settings ----------

    private static Dictionary<string, string?> Suitable() => new()
    {
        ["AllowedHosts"] = "procurement.example", ["Startup:SeedSampleData"] = "false", ["Startup:ApplyMigrations"] = "false", ["ConnectionStrings:Procurement"] = "Data Source=/srv/a.db", ["ConnectionStrings:GovernanceAudit"] = "Data Source=/srv/b.db", ["ConnectionStrings:Identity"] = "Data Source=/srv/c.db", ["Identity:KeyFolder"] = "/srv/keys",
        ["GovernanceAudit:Ledger:Enabled"] = "true", ["GovernanceAudit:Ledger:VerifierReportPath"] = "/srv/r/latest.json", ["GovernanceAudit:Incidents:LogPath"] = "/srv/i.jsonl",
        ["Orders:Ledger:Path"] = "/srv/orders/ledger.jsonl", ["Orders:Ledger:CheckpointPath"] = "/mnt/other/checkpoint.json", ["Orders:KeyFolder"] = "/srv/order-keys", ["Logging:LogLevel:Default"] = "Information",
    };

    private static IConfiguration Build(Dictionary<string, string?> values) => new ConfigurationBuilder().AddInMemoryCollection(values).Build();

    [Theory]
    [InlineData("AllowedHosts", "*", "CFG_ALLOWED_HOSTS_OPEN")]
    [InlineData("AllowedHosts", "a.example; *", "CFG_ALLOWED_HOSTS_OPEN")]
    [InlineData("AllowedHosts", null, "CFG_ALLOWED_HOSTS_OPEN")]
    [InlineData("ConnectionStrings:Identity", null, "CFG_IDENTITY_DATABASE_LOCATION_NOT_SET")]
    [InlineData("Identity:KeyFolder", " ", "CFG_IDENTITY_KEY_FOLDER_NOT_SET")]
    [InlineData("Startup:SeedSampleData", null, "CFG_SAMPLE_DATA_ON")]
    [InlineData("Startup:ApplyMigrations", "true", "CFG_SCHEMA_CHANGES_AT_START")]
    [InlineData("ConnectionStrings:Procurement", null, "CFG_DATABASE_LOCATION_NOT_SET")]
    [InlineData("ConnectionStrings:GovernanceAudit", " ", "CFG_AUDIT_DATABASE_LOCATION_NOT_SET")]
    [InlineData("GovernanceAudit:Ledger:Enabled", null, "CFG_LEDGER_WRITER_OFF")]
    [InlineData("GovernanceAudit:Ledger:VerifierReportPath", "", "CFG_VERIFIER_REPORT_NOT_USED")]
    [InlineData("GovernanceAudit:Incidents:LogPath", null, "CFG_INCIDENT_LOG_OFF")]
    [InlineData("Orders:Ledger:Path", null, "CFG_ORDER_LEDGER_LOCATION_NOT_SET")]
    [InlineData("Orders:KeyFolder", " ", "CFG_ORDER_KEY_FOLDER_NOT_SET")]
    [InlineData("Orders:Ledger:CheckpointPath", null, "CFG_ORDER_CHECKPOINT_NOT_APART")]
    [InlineData("Orders:Ledger:CheckpointPath", "/srv/orders/checkpoint.json", "CFG_ORDER_CHECKPOINT_NOT_APART")]
    [InlineData("Logging:Console:LogLevel:Microsoft", "debug", "CFG_LOGS_TOO_DETAILED")]
    [InlineData("Logging:LogLevel:Default", "Trace", "CFG_LOGS_TOO_DETAILED")]
    public void Every_development_setting_is_named(string key, string? value, string code)
    {
        Assert.Empty(ProductionSettings.Problems(Build(Suitable())));
        var values = Suitable();
        values[key] = value;

        Assert.Equal([code], ProductionSettings.Problems(Build(values)));
    }

    [Theory]
    [InlineData("appsettings.json", true)]
    [InlineData("secrets.json", false)]
    public void An_API_key_in_a_settings_file_is_noticed_and_never_repeated(string file, bool noticed)
    {
        var folder = Directory.CreateTempSubdirectory("settings-").FullName;
        File.WriteAllText(Path.Combine(folder, file), """{"ProcurementAgent":{"ApiKey":"sk-not-a-real-key"}}""");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(Suitable()).SetBasePath(folder).AddJsonFile(file).Build();

        Assert.Equal(noticed ? ["CFG_API_KEY_IN_SETTINGS_FILE"] : [], ProductionSettings.Problems(configuration));
        Directory.Delete(folder, true);
    }

    private static IConfiguration Example()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Procurement.slnx")))
        {
            folder = folder.Parent;
        }

        return new ConfigurationBuilder().AddJsonFile(Path.Combine(folder!.FullName, "deployment", "appsettings.Production.example.json")).Build();
    }

    [Fact]
    public void The_example_settings_file_is_suitable_and_holds_no_key()
    {
        Assert.Empty(ProductionSettings.Problems(Example()));
        Assert.DoesNotContain(Example().AsEnumerable(), p => p.Key.Contains("ApiKey", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The real program in its own process, started as Production with the example settings and this test's folders.</summary>
    private static System.Diagnostics.Process StartApi(TrailWorld w, Action<Dictionary<string, string>>? change = null)
    {
        var settings = Example().AsEnumerable().Where(p => p.Value is not null).ToDictionary(p => p.Key.Replace(":", "__", StringComparison.Ordinal), p => p.Value!);
        settings["AllowedHosts"] = "127.0.0.1";
        settings["ConnectionStrings__Procurement"] = $"Data Source={GovernedHost.ProcurementPath(w)}";
        settings["ConnectionStrings__GovernanceAudit"] = $"Data Source={w.DatabasePath}";
        settings["ConnectionStrings__Identity"] = $"Data Source={Path.Combine(w.Folder, "db", "procurement.identity.db")}";
        settings["Identity__KeyFolder"] = Path.Combine(w.Folder, "identity-keys");
        settings["GovernanceAudit__Ledger__LedgerPath"] = w.LedgerPath;
        settings["GovernanceAudit__Ledger__CustodyFolder"] = Path.Combine(w.Folder, "custody");
        settings["GovernanceAudit__Ledger__VerifierReportPath"] = Path.Combine(w.ReportsFolder, "latest.json");
        settings["GovernanceAudit__Incidents__LogPath"] = w.IncidentsPath;
        settings["Orders__Ledger__Path"] = Path.Combine(w.Folder, "order-ledger", "ledger.jsonl");
        settings["Orders__Ledger__CheckpointPath"] = Path.Combine(w.Folder, "order-checkpoint", "checkpoint.json");
        settings["Orders__KeyFolder"] = Path.Combine(w.Folder, "order-keys");
        settings["ASPNETCORE_ENVIRONMENT"] = "Production";
        settings["DOTNET_ENVIRONMENT"] = "Production";
        settings["ASPNETCORE_URLS"] = "http://127.0.0.1:0";
        settings["OPENAI_API_KEY"] = string.Empty; // whatever this computer has, the test uses none
        change?.Invoke(settings);
        return TrailWorld.Start("Procurement.Api", settings);
    }

    [Fact]
    public async Task The_real_program_starts_with_the_example_settings_writes_JSON_lines_and_answers_only_its_own_host_name()
    {
        await using var w = new TrailWorld();
        await using (var host = new GovernedHost(w))
        {
            _ = host.Services; // makes the databases, as the separate upgrade step would
        }

        using var process = StartApi(w);
        try
        {
            string? address = null;
            using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(90));
            while (address is null && await process.StandardOutput.ReadLineAsync(limit.Token) is { } line)
            {
                var entry = JsonDocument.Parse(line).RootElement; // every line is one JSON object
                address = System.Text.RegularExpressions.Regex.Match(entry.GetProperty("Message").GetString()!, @"^Now listening on: (http://\S+)").Groups[1] is { Success: true } g ? g.Value : null;
            }

            Assert.NotNull(address);
            using var client = new HttpClient { BaseAddress = new Uri(address!) };
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/health/live")).StatusCode);
            // The first request after a start also loads the database code of all the checks. On a busy computer that alone can take longer than the 3 seconds each check has.
            // This test is about the settings, so it judges the second answer. A problem that stays is still there then.
            using var first = await client.GetAsync("/health/ready");
            var ready = JsonDocument.Parse(await client.GetStringAsync("/health/ready")).RootElement;
            var bad = ready.GetProperty("checks").EnumerateArray().Where(c => c.GetProperty("status").GetString() != "Healthy").Select(c => c.GetProperty("code").GetString()!).ToArray();
            Assert.Equal(["AGENT_NOT_CONFIGURED"], bad);
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/products")).StatusCode); // Phase 10: nobody is signed in
            Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/auth/session")).StatusCode);
            using var stranger = new HttpRequestMessage(HttpMethod.Get, "/api/products");
            stranger.Headers.Host = "somebody-else.example";
            Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(stranger)).StatusCode);
        }
        finally
        {
            process.Kill();
        }
    }

    [Fact]
    public async Task The_real_program_does_not_start_with_a_development_setting_when_suitable_settings_are_required()
    {
        await using var w = new TrailWorld();
        using var process = StartApi(w, s => s["Startup__SeedSampleData"] = "true");
        var (output, error) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());

        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(90));

        Assert.NotEqual(0, process.ExitCode);
        Assert.Contains("CFG_SAMPLE_DATA_ON", await output + await error);
        Assert.False(File.Exists(GovernedHost.ProcurementPath(w))); // it stopped before it touched anything
    }

    [Fact]
    public async Task As_Production_the_application_names_the_problems_or_refuses_to_start_if_that_is_asked_for()
    {
        await using var w = new TrailWorld();
        await using (var host = new GovernedHost(w) { EnvironmentName = "Production" })
        {
            await host.RunAsync();
            var line = Assert.Single(host.Logs, l => l.Event.Id == 9010);
            Assert.Contains("CFG_SAMPLE_DATA_ON", (string)line.Fields["Codes"]!);
        }

        await using (var host = new GovernedHost(w))
        {
            await host.RunAsync();
            Assert.DoesNotContain(host.Logs, l => l.Event.Id == 9010); // development and tests are not disturbed
        }

        await using var strict = new GovernedHost(w, settings: v => v[ProductionSettings.RequireKey] = "true");
        var refused = Assert.ThrowsAny<Exception>(() => strict.CreateClient());
        Assert.Contains("CFG_SAMPLE_DATA_ON", refused.ToString());
    }
}
