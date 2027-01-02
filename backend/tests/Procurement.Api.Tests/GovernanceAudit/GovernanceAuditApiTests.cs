using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Api.Agent;
using Procurement.Api.GovernanceAudit;
using Procurement.Core.Audit;
using Procurement.Api.Tests.Agent;
using Procurement.Infrastructure.GovernanceAudit;
using Procurement.Api.Tests.Identity;

namespace Procurement.Api.Tests.GovernanceAudit;

/// <summary>A real API host with two separate temporary database files, which can be stopped and started again over the SAME files (restart tests).</summary>
internal sealed class AuditApiFactory : WebApplicationFactory<Program>
{
    public string Folder { get; }

    public string ProcurementPath { get; }

    public string AuditPath { get; }

    public Dictionary<string, string?> Extra { get; } = new();

    /// <summary>Optional extra service changes for one test (for example a register that waits for a signal).</summary>
    public Action<IServiceCollection>? ServiceChanges { get; set; }

    public AuditApiFactory(string? folder = null)
    {
        Folder = folder ?? Path.Combine(Path.GetTempPath(), $"audit-api-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(Folder);
        ProcurementPath = Path.Combine(Folder, "procurement.db");
        AuditPath = Path.Combine(Folder, "audit.db");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.ConfigureAppConfiguration((_, configuration) =>
        {
            var values = new Dictionary<string, string?>
            {
                ["ConnectionStrings:Procurement"] = $"Data Source={ProcurementPath};Pooling=False",
                ["ConnectionStrings:GovernanceAudit"] = $"Data Source={AuditPath};Pooling=False",
            };
            foreach (var pair in Extra)
            {
                values[pair.Key] = pair.Value;
            }

            configuration.AddInMemoryCollection(values);
        });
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
                    var categories = await tools.GetCategoriesAsync();
                    foreach (var category in categories.Data!)
                    {
                        await tools.SearchProductsAsync(categoryId: category.Id, maxResults: 25);
                    }
                },
                Normalize = _ => new NormalizedRequestDraft { ItemDescription = "stapler", Quantity = 1 },
            });
            ServiceChanges?.Invoke(s);
        });
    }

    /// <summary>Phase 10: the application needs a signed-in Requester. The client signs in through the real endpoint.</summary>
    protected override void ConfigureClient(HttpClient client)
    {
        base.ConfigureClient(client);
        Identity.TestSignIn.AsRequester(this, client);
    }

    public void DeleteFolder()
    {
        try
        {
            SqliteConnection.ClearAllPools();
            Directory.Delete(Folder, true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp folder is harmless.
        }
    }
}

/// <summary>
/// Phase 2, owner instructions 3 and 4: the five statuses and the additive API response, and the register failing, restarting, running with many requests at once, and failing safely.
/// Only temporary development data is used. T2-10 to T2-18, T2-25 to T2-33.
/// </summary>
public class GovernanceAuditApiTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly List<AuditApiFactory> _factories = new();

    public void Dispose()
    {
        foreach (var f in _factories)
        {
            f.Dispose();
            f.DeleteFolder();
        }
    }

    private AuditApiFactory NewFactory(string? folder = null)
    {
        var f = new AuditApiFactory(folder);
        _factories.Add(f);
        return f;
    }

    private static object Body(string message = "I need 1 item") => new { message, industryCode = "general", costCentreCode = "MFG-001" };

    private static async Task<(HttpStatusCode Status, JsonElement Json)> PostAsync(HttpClient client, object? body = null)
    {
        var response = await client.PostAsJsonAsync("/api/procurement/runs", body ?? Body(), JsonOptions);
        var text = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, text.Length == 0 ? default : await RecordedRun.WithAsync(TestSignIn.ApplicationOf(client), JsonDocument.Parse(text).RootElement.Clone()));
    }

    private static List<(string Id, string RunId, string? Outcome, string Persistence, string Kind)> Rows(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT GovernanceDecisionId, RunId, GovernanceOutcome, LatestPersistenceStatus, RecordKind FROM GovernanceDecisionRecords ORDER BY RecordedAt";
        using var r = cmd.ExecuteReader();
        var list = new List<(string, string, string?, string, string)>();
        while (r.Read())
        {
            list.Add((r.GetString(0), r.GetString(1), r.IsDBNull(2) ? null : r.GetString(2), r.GetString(3), r.GetString(4)));
        }

        return list;
    }

    private static string Sha(string path) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)));

    // ---------- one request, one row, additive response ----------

    [Fact]
    public async Task One_run_saves_one_register_row_and_the_response_carries_an_additive_audit_object_with_exact_fields()
    {
        var f = NewFactory();
        var (status, json) = await PostAsync(f.CreateClient());

        Assert.Equal(HttpStatusCode.OK, status);
        var governance = json.GetProperty("governance");
        var audit = governance.GetProperty("audit");
        var names = audit.EnumerateObject().Select(p => p.Name).OrderBy(n => n, StringComparer.Ordinal).ToArray();
        Assert.Equal(new[] { "checkpointStatus", "completenessStatus", "governanceDecisionId", "integrityStatus", "notice", "persistenceStatus", "reasonCode", "registerStatus" }, names);
        Assert.Equal("Recorded", audit.GetProperty("registerStatus").GetString());
        Assert.Equal("NotAttempted", audit.GetProperty("persistenceStatus").GetString());
        Assert.Equal("NotPersisted", audit.GetProperty("completenessStatus").GetString());
        Assert.Equal("NotVerified", audit.GetProperty("integrityStatus").GetString());
        Assert.Equal("NotCheckpointed", audit.GetProperty("checkpointStatus").GetString());
        Assert.NotEqual("Complete", audit.GetProperty("completenessStatus").GetString());
        // The audit object holds no governance outcome. It sits beside the governance result, not inside it.
        Assert.False(audit.TryGetProperty("outcome", out _));
        Assert.False(audit.TryGetProperty("governanceOutcome", out _));
        Assert.False(governance.GetProperty("procurementApproved").GetBoolean());
        Assert.False(json.GetProperty("purchaseOrderCreated").GetBoolean());

        var row = Assert.Single(Rows(f.AuditPath));
        Assert.Equal(audit.GetProperty("governanceDecisionId").GetString(), row.Id);
        Assert.Equal(json.GetProperty("runId").GetString(), row.RunId);
        Assert.Equal("Evaluated", row.Kind);
        Assert.Equal(governance.GetProperty("decision").GetString(), row.Outcome);
        // The optional audit ledger is off. The only ledger is the evidence ledger, which has the events of this one request.
        var ledger = Assert.Single(Directory.EnumerateFiles(f.Folder, "*.jsonl", SearchOption.AllDirectories));
        Assert.EndsWith(Path.Combine("procurement.order-evidence", "ledger.jsonl"), ledger, StringComparison.Ordinal);
        Assert.All(File.ReadAllLines(ledger), line => Assert.Contains("\"REQ-" + row.RunId + "\"", line, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Existing_response_fields_are_unchanged_and_audit_is_the_only_addition()
    {
        var f = NewFactory();
        var (_, json) = await PostAsync(f.CreateClient());

        var governanceKeys = json.GetProperty("governance").EnumerateObject().Select(p => p.Name).ToHashSet();
        var expected = new[] { "evaluated", "decision", "cleared", "procurementApproved", "conditions", "notice" };
        Assert.All(expected, key => Assert.Contains(key, governanceKeys));
        Assert.Contains("audit", governanceKeys);
        Assert.Equal(expected.Length + 1, governanceKeys.Count);
    }

    [Fact]
    public async Task A_clarification_run_has_no_proposal_so_no_governance_and_no_register_row()
    {
        var f = NewFactory();
        var client = f.WithWebHostBuilder(b => b.ConfigureTestServices(s =>
        {
            foreach (var d in s.Where(d => d.ServiceType == typeof(IProcurementModel)).ToList())
            {
                s.Remove(d);
            }

            s.AddSingleton<IProcurementModel>(new ScriptedModel { Normalize = _ => new NormalizedRequestDraft { ItemDescription = null, Quantity = null } });
        })).CreateClient();

        var (status, json) = await PostAsync(client, Body("hello"));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Empty(Rows(f.AuditPath));
        if (json.TryGetProperty("governance", out var g) && g.ValueKind == JsonValueKind.Object)
        {
            Assert.False(g.TryGetProperty("audit", out var a) && a.ValueKind == JsonValueKind.Object);
        }
    }

    [Fact]
    public async Task Two_identical_requests_make_two_runs_with_two_different_decision_ids()
    {
        var f = NewFactory();
        var client = f.CreateClient();

        var (_, a) = await PostAsync(client);
        var (_, b) = await PostAsync(client);

        var rows = Rows(f.AuditPath);
        Assert.Equal(2, rows.Count);
        Assert.Equal(2, rows.Select(r => r.Id).Distinct().Count());
        Assert.NotEqual(a.GetProperty("runId").GetString(), b.GetProperty("runId").GetString());
    }

    // ---------- isolation at API level (instruction 1) ----------

    [Fact]
    public async Task The_two_databases_are_separate_files_each_holding_only_its_own_tables_and_the_procurement_file_has_no_audit_table()
    {
        var f = NewFactory();
        await PostAsync(f.CreateClient());
        f.Dispose();

        Assert.NotEqual(f.ProcurementPath, f.AuditPath);
        Assert.Contains("GovernanceDecisionRecords", Tables(f.AuditPath));
        Assert.DoesNotContain("GovernanceDecisionRecords", Tables(f.ProcurementPath));
        Assert.DoesNotContain("Products", Tables(f.AuditPath));
        Assert.Contains("Products", Tables(f.ProcurementPath));
    }

    private static string[] Tables(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT name FROM sqlite_master WHERE type='table'";
        using var r = cmd.ExecuteReader();
        var names = new List<string>();
        while (r.Read())
        {
            names.Add(r.GetString(0));
        }

        return names.ToArray();
    }

    [Fact]
    public async Task Saving_audit_rows_does_not_change_one_byte_of_the_procurement_database_content_tables()
    {
        var f = NewFactory();
        var client = f.CreateClient();
        await PostAsync(client); // first run also seeds and warms everything
        var before = ProductsSnapshot(f.ProcurementPath);

        for (var i = 0; i < 5; i++)
        {
            await PostAsync(client);
        }

        Assert.Equal(before, ProductsSnapshot(f.ProcurementPath));
        Assert.Equal(6, Rows(f.AuditPath).Count);
    }

    private static string ProductsSnapshot(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False;Mode=ReadOnly");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT group_concat(Id || ':' || Name, '|') FROM (SELECT Id, Name FROM Products ORDER BY Id)";
        return (string?)cmd.ExecuteScalar() ?? string.Empty;
    }

    [Fact]
    public async Task A_write_lock_held_on_the_audit_file_does_not_block_or_change_the_governance_result_and_the_response_is_NotRecorded()
    {
        var f = NewFactory();
        var client = f.CreateClient();
        var (_, baseline) = await PostAsync(client);

        using var locker = new SqliteConnection($"Data Source={f.AuditPath};Pooling=False");
        locker.Open();
        using (var begin = locker.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
        }

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var (status, locked) = await PostAsync(client);
        clock.Stop();

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Took {clock.ElapsedMilliseconds} ms.");
        Assert.Equal(baseline.GetProperty("governance").GetProperty("decision").GetString(), locked.GetProperty("governance").GetProperty("decision").GetString());
        Assert.Equal(baseline.GetProperty("governance").GetProperty("cleared").GetBoolean(), locked.GetProperty("governance").GetProperty("cleared").GetBoolean());
        Assert.Equal("NotRecorded", locked.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString());
        Assert.Equal("NotAttempted", locked.GetProperty("governance").GetProperty("audit").GetProperty("persistenceStatus").GetString());

        // The procurement database kept working while the audit file was locked (that was the failure in finding H1).
        Assert.NotEmpty(ProductsSnapshot(f.ProcurementPath));
    }

    // ---------- failure handling ----------

    [Fact]
    public async Task A_dropped_register_table_gives_NotRecorded_and_the_same_governance_result_with_no_queue_and_no_file()
    {
        var f = NewFactory();
        var client = f.CreateClient();
        var (_, baseline) = await PostAsync(client);
        using (var c = new SqliteConnection($"Data Source={f.AuditPath};Pooling=False"))
        {
            c.Open();
            using var cmd = c.CreateCommand();
            cmd.CommandText = "DROP TABLE GovernanceDecisionRecords";
            cmd.ExecuteNonQuery();
        }

        var (status, broken) = await PostAsync(client);

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal(baseline.GetProperty("governance").GetProperty("decision").GetString(), broken.GetProperty("governance").GetProperty("decision").GetString());
        var audit = broken.GetProperty("governance").GetProperty("audit");
        Assert.Equal("NotRecorded", audit.GetProperty("registerStatus").GetString());
        Assert.Equal("REG_UNAVAILABLE", audit.GetProperty("reasonCode").GetString());
        Assert.DoesNotContain("GovernanceDecisionRecords", audit.GetProperty("notice").GetString());
        Assert.DoesNotContain(Directory.EnumerateFiles(f.Folder), p => !p.EndsWith(".db", StringComparison.OrdinalIgnoreCase) && !p.Contains(".db-"));
    }

    [Fact]
    public async Task A_missing_audit_folder_at_start_up_does_not_stop_the_API_and_every_decision_is_NotRecorded()
    {
        var f = NewFactory();
        var missing = Path.Combine(f.Folder, "does-not-exist", "audit.db");
        f.Extra["ConnectionStrings:GovernanceAudit"] = $"Data Source={missing};Pooling=False";

        var (status, json) = await PostAsync(f.CreateClient());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("NotRecorded", json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString());
        Assert.False(File.Exists(missing));
    }

    [Fact]
    public async Task An_audit_path_equal_to_the_procurement_path_is_refused_so_nothing_is_shared_and_the_response_is_NotRecorded()
    {
        var f = NewFactory();
        f.Extra["ConnectionStrings:GovernanceAudit"] = $"Data Source={f.ProcurementPath};Pooling=False";
        var before = Tables(CreateProcurementCopyOf(f));

        var (status, json) = await PostAsync(f.CreateClient());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("NotRecorded", json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString());
        Assert.DoesNotContain("GovernanceDecisionRecords", Tables(f.ProcurementPath));
        Assert.DoesNotContain("GovernanceDecisionRecords", before);
    }

    private static string CreateProcurementCopyOf(AuditApiFactory f)
    {
        // The procurement file may not exist yet before the host starts. An empty copy is enough for the "before" list.
        var copy = Path.Combine(f.Folder, "empty.db");
        using var c = new SqliteConnection($"Data Source={copy};Pooling=False");
        c.Open();
        return copy;
    }

    [Fact]
    public async Task An_in_memory_audit_setting_is_refused_and_the_response_is_NotRecorded()
    {
        var f = NewFactory();
        f.Extra["ConnectionStrings:GovernanceAudit"] = "Data Source=:memory:";

        var (status, json) = await PostAsync(f.CreateClient());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("NotRecorded", json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString());
    }

    // ---------- restart ----------

    [Fact]
    public async Task Rows_survive_an_application_restart_and_new_rows_continue_after_it()
    {
        var folder = Path.Combine(Path.GetTempPath(), $"audit-api-restart-{Guid.NewGuid():N}");
        var first = NewFactory(folder);
        var (_, a) = await PostAsync(first.CreateClient());
        var idBefore = a.GetProperty("governance").GetProperty("audit").GetProperty("governanceDecisionId").GetString();
        first.Dispose();
        var rowsBefore = Rows(first.AuditPath);
        var hashBefore = Sha(first.AuditPath);
        Assert.Single(rowsBefore);

        var second = NewFactory(folder); // a new application over the same two files
        var (status, b) = await PostAsync(second.CreateClient());

        Assert.Equal(HttpStatusCode.OK, status);
        var rows = Rows(second.AuditPath);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, r => r.Id == idBefore);
        Assert.Equal("Recorded", b.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString());
        Assert.NotEqual(hashBefore, Sha(second.AuditPath)); // it changed only because a new row was added
    }

    [Fact]
    public async Task A_restart_with_a_corrupt_audit_file_still_starts_the_API_and_the_decision_is_NotRecorded()
    {
        var f = NewFactory();
        File.WriteAllText(f.AuditPath, "this is not a sqlite database, only text for a test");

        var (status, json) = await PostAsync(f.CreateClient());

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("NotRecorded", json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString());
        Assert.False(json.GetProperty("purchaseOrderCreated").GetBoolean());
    }

    // ---------- concurrency ----------

    [Fact]
    public void A_burst_of_requests_does_not_have_to_wait_for_new_worker_threads()
    {
        _ = NewFactory().Services; // the application sets this when it starts

        ThreadPool.GetMinThreads(out var workers, out _);

        Assert.True(workers >= 64, $"only {workers} threads at once");
    }

    [Fact]
    public async Task Twenty_parallel_requests_give_twenty_distinct_rows_each_matching_its_own_response_and_no_governance_flip()
    {
        var f = NewFactory();
        var client = f.CreateClient();
        var (_, baseline) = await PostAsync(client);
        var baselineOutcome = baseline.GetProperty("governance").GetProperty("decision").GetString();

        var results = await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => PostAsync(client)));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.All(results, r => Assert.Equal(baselineOutcome, r.Json.GetProperty("governance").GetProperty("decision").GetString()));
        var ids = results.Select(r => r.Json.GetProperty("governance").GetProperty("audit").GetProperty("governanceDecisionId").GetString()!).ToArray();
        Assert.Equal(20, ids.Distinct().Count());
        var rows = Rows(f.AuditPath);
        Assert.Equal(21, rows.Count);
        Assert.All(results, r =>
            Assert.Contains(rows, row => row.Id == r.Json.GetProperty("governance").GetProperty("audit").GetProperty("governanceDecisionId").GetString()
                                         && row.RunId == r.Json.GetProperty("runId").GetString()));
        Assert.All(results, r => Assert.Equal("Recorded", r.Json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString()));
    }

    [Fact]
    public async Task Fifty_parallel_requests_give_fifty_distinct_rows_and_no_lost_audit_record()
    {
        var f = NewFactory();
        var client = f.CreateClient();
        var (_, baseline) = await PostAsync(client);
        var baselineDecision = baseline.GetProperty("governance").GetProperty("decision").GetString();

        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => PostAsync(client)));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.All(results, r => Assert.Equal(baselineDecision, r.Json.GetProperty("governance").GetProperty("decision").GetString()));
        Assert.All(results, r => Assert.Equal("Recorded", r.Json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString()));
        Assert.Equal(51, Rows(f.AuditPath).Count);
        Assert.Equal(50, results.Select(r => r.Json.GetProperty("governance").GetProperty("audit").GetProperty("governanceDecisionId").GetString()).Distinct().Count());
    }

    /// <summary>Runs <see cref="Before"/> while the register holds its write turn, so it acts like a slow or a failing disk under every new audit row.</summary>
    private sealed class BeforeAuditSave : SaveChangesInterceptor
    {
        public Func<Task> Before { get; set; } = () => Task.CompletedTask;

        /// <summary>How many new rows each save carried, in order. The register does one save at a time.</summary>
        public ConcurrentQueue<int> Rows { get; } = new();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            Rows.Enqueue(eventData.Context!.ChangeTracker.Entries().Count(e => e.State == EntityState.Added));
            await Before();
            return result;
        }
    }

    /// <summary>
    /// Lets requests meet just before the real recorder, so that they reach the register together however long each one took to get there. The recorder's own time limits
    /// start after the meeting. It changes nothing in what is recorded or answered.
    /// </summary>
    private sealed class Meeting(int expected)
    {
        private readonly TaskCompletionSource _allHere = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _go = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _allWaiting = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _here;
        private int _waiting;

        /// <summary>Every request has its governance decision and stands before the recorder.</summary>
        public Task AllHere => _allHere.Task;

        /// <summary>Every request has given its row to the register and waits for the answer.</summary>
        public Task AllWaiting => _allWaiting.Task;

        /// <summary>What the recorder has promised to each request.</summary>
        public ConcurrentBag<Task<GovernanceAuditStatus>> Answers { get; } = new();

        public void Go() => _go.TrySetResult();

        public async Task<GovernanceAuditStatus> RecordAsync(IGovernanceAuditRecorder recorder, GovernanceAuditInput input)
        {
            if (Interlocked.Increment(ref _here) == expected)
            {
                _allHere.TrySetResult();
            }

            await _go.Task;
            var answer = recorder.RecordAsync(input); // comes back as soon as it has to wait: the row is then in the register's queue, or in the open commit
            Answers.Add(answer);
            if (Interlocked.Increment(ref _waiting) == expected)
            {
                _allWaiting.TrySetResult();
            }

            return await answer;
        }
    }

    private sealed class MeetingRecorder(IGovernanceAuditRecorder recorder, Func<Meeting?> meeting) : IGovernanceAuditRecorder
    {
        public Task<GovernanceAuditStatus> RecordAsync(GovernanceAuditInput input) => meeting() is { } m ? m.RecordAsync(recorder, input) : recorder.RecordAsync(input);
    }

    // The same fifty requests on a slow disk, through the whole API. How long each request takes to reach the register depends on the machine, so nothing here depends on it:
    // the first commit is held open until the other forty-nine rows wait behind it. One commit per row would need fifty commits (15 seconds here), past the limit of 10 seconds.
    // The timing against the usual limit is tested at the register, without the web pipeline.
    [Fact]
    public async Task Fifty_parallel_requests_on_a_slow_audit_disk_share_commits_and_each_has_its_own_row()
    {
        var disk = new BeforeAuditSave();
        Meeting? meeting = null;
        var f = NewFactory();
        f.Extra["GovernanceAudit:TotalLimit"] = "00:00:10";
        f.Extra["GovernanceAudit:RegisterLimit"] = "00:00:10";
        f.ServiceChanges = s =>
        {
            s.ConfigureDbContext<GovernanceAuditDbContext>(o => o.AddInterceptors(disk));
            s.AddScoped<IGovernanceAuditRecorder>(sp => new MeetingRecorder(new GovernanceAuditRecorder(sp), () => meeting));
        };
        var client = f.CreateClient();
        await PostAsync(client);
        var before = Assert.Single(Rows(f.AuditPath));
        disk.Rows.Clear();
        meeting = new Meeting(50);
        var firstCommit = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        disk.Before = async () =>
        {
            await firstCommit.Task; // only the first save can wait here: the others come after it
            await Task.Delay(300);
        };

        var requests = Enumerable.Range(0, 50).Select(_ => PostAsync(client)).ToList();
        var anAnswer = Task.WhenAny(requests); // no request can be answered yet. If one is, something failed: do not wait for the others, the checks below then say what.
        await Task.WhenAny(meeting.AllHere, anAnswer);
        meeting.Go();
        await Task.WhenAny(meeting.AllWaiting, anAnswer);
        var answeredWhileHeld = meeting.Answers.Count(a => a.IsCompleted);
        var savesWhileHeld = disk.Rows.ToArray();
        firstCommit.SetResult();
        var results = await Task.WhenAll(requests);

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.Equal(0, answeredWhileHeld); // nobody is told anything while no commit is finished
        Assert.Equal(new[] { 1 }, savesWhileHeld);
        Assert.All(results, r => Assert.Equal("Recorded", r.Json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString()));
        var answers = results.Select(r => (Id: r.Json.GetProperty("governance").GetProperty("audit").GetProperty("governanceDecisionId").GetString()!, RunId: r.Json.GetProperty("runId").GetString()!)).ToList();
        Assert.Equal(50, answers.Select(a => a.Id).Distinct().Count());
        // Exactly the fifty answered decisions are stored, each once and with its own run: none lost, none twice, none that nobody was told about.
        var rows = Rows(f.AuditPath).Select(r => (r.Id, r.RunId)).Where(r => r.Id != before.Id).ToList();
        Assert.Equal(answers.Order(), rows.Order());
        Assert.Equal(new[] { 1, 49 }, disk.Rows); // the rows that waited together share one commit
    }

    [Fact]
    public async Task Fifty_parallel_requests_against_a_failing_audit_store_keep_their_decision_and_none_says_Recorded()
    {
        var disk = new BeforeAuditSave();
        var f = NewFactory();
        f.ServiceChanges = s => s.ConfigureDbContext<GovernanceAuditDbContext>(o => o.AddInterceptors(disk));
        var client = f.CreateClient();
        var (_, baseline) = await PostAsync(client);
        disk.Before = () => throw new IOException("the disk failed");

        var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => PostAsync(client)));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.All(results, r => Assert.Equal(baseline.GetProperty("governance").GetProperty("decision").GetString(), r.Json.GetProperty("governance").GetProperty("decision").GetString()));
        // NotRecorded when the failure is seen in time; on an overloaded machine the answer may come first and say Unconfirmed. It must never say Recorded.
        Assert.All(results, r => Assert.Contains(r.Json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString(), new[] { "NotRecorded", "Unconfirmed" }));
        Assert.Single(Rows(f.AuditPath));
    }

    [Fact]
    public async Task Parallel_requests_while_the_audit_file_is_locked_all_finish_with_the_same_governance_result_and_NotRecorded()
    {
        var f = NewFactory();
        var client = f.CreateClient();
        var (_, baseline) = await PostAsync(client);
        using var locker = new SqliteConnection($"Data Source={f.AuditPath};Pooling=False");
        locker.Open();
        using (var begin = locker.CreateCommand())
        {
            begin.CommandText = "BEGIN IMMEDIATE";
            begin.ExecuteNonQuery();
        }

        var results = await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => PostAsync(client)));

        Assert.All(results, r => Assert.Equal(HttpStatusCode.OK, r.Status));
        Assert.All(results, r => Assert.Equal(baseline.GetProperty("governance").GetProperty("decision").GetString(), r.Json.GetProperty("governance").GetProperty("decision").GetString()));
        // The first save fails after SQLite's own wait (NotRecorded). Saves queued behind it may be slower than the audit time limit, so their answer is
        // Unconfirmed (the register might still finish them). What must NEVER appear is "Recorded", because nothing was stored.
        Assert.All(results, r => Assert.Contains(r.Json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString(), new[] { "NotRecorded", "Unconfirmed" }));
        Assert.All(results, r => Assert.NotEqual("Complete", r.Json.GetProperty("governance").GetProperty("audit").GetProperty("completenessStatus").GetString()));
        Assert.Single(Rows(f.AuditPath));
    }

    // ---------- data minimisation at API level (instruction 2) ----------

    [Fact]
    public async Task The_stored_row_holds_no_request_text_names_or_exception_text_in_any_column()
    {
        var f = NewFactory();
        const string marker = "MARKER-REQUEST-TEXT-XYZ";
        await PostAsync(f.CreateClient(), new { message = $"I need 1 item {marker}", industryCode = "general", costCentreCode = "MFG-001" });
        f.Dispose();

        using var c = new SqliteConnection($"Data Source={f.AuditPath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT * FROM GovernanceDecisionRecords";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        var all = string.Join("|", Enumerable.Range(0, r.FieldCount).Select(i => r.IsDBNull(i) ? "" : r.GetValue(i)?.ToString()));
        Assert.DoesNotContain(marker, all);
        Assert.DoesNotContain("stapler", all, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Exception", all);
        Assert.DoesNotContain("Northwind", all);
        Assert.DoesNotContain("Contoso", all);
    }

    [Fact]
    public async Task Different_policy_configuration_gives_a_different_stored_configuration_hash()
    {
        var a = NewFactory();
        var b = NewFactory();
        b.Extra["Governance:StockEvidenceMaxAge"] = "00:10:00";
        await PostAsync(a.CreateClient());
        await PostAsync(b.CreateClient());
        a.Dispose();
        b.Dispose();

        Assert.NotEqual(ConfigHash(a.AuditPath), ConfigHash(b.AuditPath));
    }

    private static string ConfigHash(string path)
    {
        using var c = new SqliteConnection($"Data Source={path};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT PolicyConfigurationHash FROM GovernanceDecisionRecords LIMIT 1";
        return (string)cmd.ExecuteScalar()!;
    }
}
