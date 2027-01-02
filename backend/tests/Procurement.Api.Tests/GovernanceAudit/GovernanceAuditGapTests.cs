using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Procurement.Api.Agent;
using Procurement.Api.GovernanceAudit;
using Procurement.Api.Tests.Agent;
using Procurement.Core.Audit;
using Procurement.Governance.Policies;
using Procurement.Api.Tests.Identity;

namespace Procurement.Api.Tests.GovernanceAudit;

/// <summary>
/// Phase 2, fix cycle 2: the gaps the independent review listed. T2-28 (HTTP cancellation), T2-29 (cancellation during evaluation), T2-33 (invalid configuration),
/// T2-37 (exactly six tools), and the Q1 matrix now asserts that each fault really happened (D-F3) and that a real evaluation failure stays an Error (D-F4).
/// </summary>
public class GovernanceAuditGapTests : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly ProcurementAgentOptions AgentOptions = new() { MaxRetries = 2, MaxWorkflowSteps = 30, MaxToolCalls = 12 };
    private readonly List<AuditApiFactory> _factories = new();

    public void Dispose()
    {
        foreach (var f in _factories)
        {
            f.Dispose();
            f.DeleteFolder();
        }
    }

    private static GovernanceAuditRecorder Recorder(FakeRegister register, FakeWriter? writer = null) =>
        new(register, new GovernanceAuditOptions { TotalLimit = TimeSpan.FromSeconds(2), RegisterLimit = TimeSpan.FromSeconds(1) }, new GovernancePolicyOptions(), writer);

    private sealed class ThrowingClock : Procurement.Governance.Providers.IGovernanceClock
    {
        public DateTimeOffset UtcNow => throw new InvalidOperationException("secret clock failure");
    }

    private static async Task<ProcurementRunResponse> RunAsync(FakeEvidence evidence, IGovernanceAuditRecorder? recorder, CancellationToken token = default, bool failEvaluation = false)
    {
        Procurement.Governance.Specifications.ProcurementGovernanceService governance;
        if (failEvaluation)
        {
            var options = new GovernancePolicyOptions();
            var spec = await Procurement.Governance.Specifications.ProcurementGovernanceSpecification.CreateActivatedAsync(options);
            var collector = new Procurement.Governance.Execution.GovernanceEvidenceCollector(new ThrowingClock(), evidence, evidence, evidence, evidence);
            governance = new Procurement.Governance.Specifications.ProcurementGovernanceService(spec, options, collector);
        }
        else
        {
            governance = await evidence.ServiceAsync();
        }

        var gate = new ProposalGovernanceGate(governance, null, recorder);
        var service = new ProcurementRunService(new FakeCatalogueQueries(), new ScriptedModel(), AgentOptions, new InMemoryConversationContextStore(), null, gate);
        return await service.RunAsync(new ProcurementRunRequest { Message = "I need 40 safety helmets", IndustryCode = "general", CostCentreCode = "MFG-001" }, token);
    }

    // ---------- D-F3: every Q1 fault must actually have happened ----------

    public static IEnumerable<object[]> ExpectedStatuses()
    {
        object[] Row(GovernanceAuditQ1Tests.Scenario s, RegisterStatus r, LedgerPersistenceStatus p, string? code) => new object[] { s, r, p, code! };
        var q = GovernanceAuditQ1Tests.Scenarios().Select(o => (GovernanceAuditQ1Tests.Scenario)o[0]).ToDictionary(s => s.Name);
        yield return Row(q["healthy register, no writer"], RegisterStatus.Recorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.WriterNotConfigured);
        yield return Row(q["healthy register, ledger Persisted"], RegisterStatus.Recorded, LedgerPersistenceStatus.Persisted, null);
        yield return Row(q["ledger Partial"], RegisterStatus.Recorded, LedgerPersistenceStatus.Partial, "WRT_PARTIAL");
        yield return Row(q["ledger NotPersisted"], RegisterStatus.Recorded, LedgerPersistenceStatus.NotPersisted, "WRT_LOCK_TIMEOUT");
        yield return Row(q["ledger Unconfirmed"], RegisterStatus.Recorded, LedgerPersistenceStatus.Unconfirmed, "WRT_APPEND_UNCONFIRMED");
        yield return Row(q["ledger writer throws"], RegisterStatus.Recorded, LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed);
        yield return Row(q["register Unavailable"], RegisterStatus.NotRecorded, LedgerPersistenceStatus.NotAttempted, "REG_UNAVAILABLE");
        yield return Row(q["register Conflict"], RegisterStatus.NotRecorded, LedgerPersistenceStatus.NotAttempted, "REG_DECISION_CONFLICT");
        yield return Row(q["register write timeout"], RegisterStatus.NotRecorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RegisterWriteTimeout);
        yield return Row(q["register throws"], RegisterStatus.NotRecorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RecorderUnavailable);
        yield return Row(q["register hangs"], RegisterStatus.Unconfirmed, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RegisterUnconfirmed);
        yield return Row(q["status update fails"], RegisterStatus.Recorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RegisterUnavailable);
        yield return Row(q["recorder throws"], RegisterStatus.NotRecorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RecorderUnavailable);
        yield return Row(q["no recorder registered"], RegisterStatus.NotRecorded, LedgerPersistenceStatus.NotAttempted, AuditReasonCodes.RecorderUnavailable);
    }

    [Fact]
    public void The_expected_status_table_covers_every_Q1_scenario()
    {
        var all = GovernanceAuditQ1Tests.Scenarios().Select(o => ((GovernanceAuditQ1Tests.Scenario)o[0]).Name).OrderBy(n => n);
        var covered = ExpectedStatuses().Select(o => ((GovernanceAuditQ1Tests.Scenario)o[0]).Name).OrderBy(n => n);
        Assert.Equal(all, covered);
    }

    [Theory]
    [MemberData(nameof(ExpectedStatuses))]
    public async Task Each_Q1_fault_really_happened_and_is_reported_truthfully_beside_an_unchanged_Allowed_decision(GovernanceAuditQ1Tests.Scenario scenario, RegisterStatus register, LedgerPersistenceStatus persistence, string? reasonCode)
    {
        var run = await RunScenarioAsync(scenario, new FakeEvidence());

        Assert.Equal("Allowed", run.Governance!.Decision);
        Assert.True(run.Governance.Cleared);
        AssertAudit(run, register, persistence, reasonCode);
    }

    [Theory]
    [MemberData(nameof(ExpectedStatuses))]
    public async Task Each_Q1_fault_really_happened_and_is_reported_truthfully_beside_an_unchanged_Denied_decision(GovernanceAuditQ1Tests.Scenario scenario, RegisterStatus register, LedgerPersistenceStatus persistence, string? reasonCode)
    {
        var run = await RunScenarioAsync(scenario, new FakeEvidence { SupplierStatus = Procurement.Core.Domain.Enums.SupplierComplianceStatus.Suspended });

        Assert.Equal("Denied", run.Governance!.Decision);
        Assert.False(run.Governance.Cleared);
        AssertAudit(run, register, persistence, reasonCode);
    }

    private static Task<ProcurementRunResponse> RunScenarioAsync(GovernanceAuditQ1Tests.Scenario scenario, FakeEvidence evidence)
    {
        IGovernanceAuditRecorder? recorder = null;
        if (!scenario.NoRecorder)
        {
            recorder = scenario.ThrowingRecorder ? new ThrowingRecorder() : Recorder(scenario.Register(), scenario.Writer());
        }

        return RunAsync(evidence, recorder);
    }

    private static void AssertAudit(ProcurementRunResponse run, RegisterStatus register, LedgerPersistenceStatus persistence, string? reasonCode)
    {
        var audit = run.Governance!.Audit!;
        Assert.Equal(register, audit.RegisterStatus);
        Assert.Equal(persistence, audit.PersistenceStatus);
        Assert.Equal(reasonCode, audit.ReasonCode);
        Assert.NotEqual(AuditCompletenessStatus.Complete, audit.CompletenessStatus); // Complete is unreachable until a later phase
        Assert.False(run.Governance.ProcurementApproved);
        Assert.False(run.PurchaseOrderCreated);
    }

    private sealed class ThrowingRecorder : IGovernanceAuditRecorder
    {
        public Task<GovernanceAuditStatus> RecordAsync(GovernanceAuditInput input) => throw new InvalidOperationException("secret recorder failure");
    }

    // ---------- D-F4: a real evaluation failure ----------

    [Fact]
    public async Task A_real_evaluation_failure_gives_Error_is_never_cleared_and_leaves_one_EvaluationError_row()
    {
        var register = new FakeRegister();
        // The governance clock throws, which governance does not turn into a denial: the gate sees a failed evaluation (no decision).
        var run = await RunAsync(new FakeEvidence(), Recorder(register), failEvaluation: true);

        Assert.Equal("Error", run.Governance!.Decision);
        Assert.False(run.Governance.Cleared);
        Assert.False(run.Governance.ProcurementApproved);
        Assert.False(run.PurchaseOrderCreated);
        var row = Assert.Single(register.Rows);
        Assert.Equal(GovernanceRecordKind.EvaluationError, row.RecordKind);
        Assert.Equal(RegisterStatus.Recorded, run.Governance.Audit!.RegisterStatus);
        Assert.Equal(AuditCompletenessStatus.EvaluationIncomplete, run.Governance.Audit.CompletenessStatus);
    }

    [Fact]
    public async Task A_real_evaluation_failure_stays_an_Error_even_when_the_register_is_down()
    {
        var register = new FakeRegister { ThrowOnRecord = true };
        var run = await RunAsync(new FakeEvidence(), Recorder(register), failEvaluation: true);

        Assert.Equal("Error", run.Governance!.Decision);
        Assert.False(run.Governance.Cleared);
        Assert.Equal(RegisterStatus.NotRecorded, run.Governance.Audit!.RegisterStatus);
    }

    // ---------- T2-29: cancellation during evaluation ----------

    [Fact]
    public async Task Cancelling_during_evaluation_stops_the_run_and_records_no_audit_row()
    {
        var register = new FakeRegister();
        using var cts = new CancellationTokenSource();
        var evidence = new FakeEvidence { OnStock = () => cts.Cancel() };

        var error = await Record.ExceptionAsync(() => RunAsync(evidence, Recorder(register), cts.Token));

        Assert.True(error is OperationCanceledException, $"Expected cancellation, got {error?.GetType().Name ?? "no exception"}.");
        Assert.Empty(register.Rows);
        Assert.Equal(0, register.RecordCalls);
    }

    // ---------- T2-37: exactly six tools ----------

    [Fact]
    public void The_agent_toolbox_offers_exactly_six_read_only_catalogue_tools_and_nothing_about_audit_or_ledger()
    {
        var methods = typeof(CatalogueToolbox).GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => m.ReturnType.IsGenericType && m.ReturnType.GetGenericTypeDefinition() == typeof(Task<>) || m.ReturnType == typeof(Task))
            .Select(m => m.Name)
            .OrderBy(n => n)
            .ToArray();

        Assert.Equal(
            new[] { "GetCategoriesAsync", "GetIndustryCatalogueAsync", "GetProductDetailsAsync", "GetSupplierDetailsAsync", "SearchProductsAsync", "SearchSuppliersAsync" },
            methods);
        Assert.DoesNotContain(typeof(CatalogueToolbox).GetConstructors().SelectMany(c => c.GetParameters()).Select(p => p.ParameterType.Name),
            n => n.Contains("Audit", StringComparison.OrdinalIgnoreCase) || n.Contains("Ledger", StringComparison.OrdinalIgnoreCase) || n.Contains("Register", StringComparison.OrdinalIgnoreCase) || n.Contains("Governance", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void The_model_adapter_registers_exactly_six_tools()
    {
        var source = File.ReadAllText(FindFile("backend/src/Procurement.Api/Agent/Model/MafProcurementModel.cs"));
        var count = System.Text.RegularExpressions.Regex.Matches(source, @"AIFunctionFactory\.Create\(").Count;
        Assert.Equal(6, count);
        var start = source.IndexOf("var aiTools", StringComparison.Ordinal);
        Assert.True(start >= 0, "The tool list in the model adapter was renamed: update this test.");
        Assert.DoesNotContain("Audit", source.Substring(start, Math.Min(900, source.Length - start)), StringComparison.OrdinalIgnoreCase);
    }

    private static string FindFile(string relative)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, relative);
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(relative);
    }

    // ---------- T2-33: invalid configuration never clears a proposal ----------

    [Theory]
    [InlineData("Governance:BudgetGammaThreshold", "-1")]
    [InlineData("Governance:StockEvidenceMaxAge", "00:00:00")]
    [InlineData("Governance:ClockSkewTolerance", "05:00:00")]
    public async Task An_invalid_governance_setting_never_clears_a_proposal_and_never_creates_an_order(string key, string value)
    {
        var f = new AuditApiFactory();
        _factories.Add(f);
        f.Extra[key] = value;

        var response = await f.CreateClient().PostAsJsonAsync("/api/procurement/runs", new { message = "I need 1 item", industryCode = "general", costCentreCode = "MFG-001" }, JsonOptions);
        var text = await response.Content.ReadAsStringAsync();

        Assert.DoesNotContain("\"cleared\":true", text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("\"purchaseOrderCreated\":true", text, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode); // a bad setting is a deployment error: the request fails, it is never answered with a clearance
        Assert.DoesNotContain("Invalid governance configuration", text, StringComparison.Ordinal);
    }

    [Fact]
    public async Task A_valid_governance_setting_is_the_control_case_and_gets_a_normal_answer()
    {
        var f = new AuditApiFactory();
        _factories.Add(f);
        f.Extra["Governance:BudgetGammaThreshold"] = "1.10";

        var response = await f.CreateClient().PostAsJsonAsync("/api/procurement/runs", new { message = "I need 1 item", industryCode = "general", costCentreCode = "MFG-001" }, JsonOptions);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    // ---------- T2-28: HTTP cancellation ----------

    [Fact]
    public async Task A_client_that_gives_up_does_not_break_the_host_or_leave_a_half_written_audit_row()
    {
        var f = new AuditApiFactory();
        _factories.Add(f);
        var client = f.CreateClient();

        for (var i = 0; i < 5; i++)
        {
            using var cts = new CancellationTokenSource();
            cts.CancelAfter(TimeSpan.FromMilliseconds(1 + i * 15));
            try
            {
                await client.PostAsJsonAsync("/api/procurement/runs", new { message = "I need 1 item", industryCode = "general", costCentreCode = "MFG-001" }, JsonOptions, cts.Token);
            }
            catch (OperationCanceledException)
            {
                // expected for some attempts
            }
        }

        // The host is still healthy and still records a decision.
        var ok = await client.PostAsJsonAsync("/api/procurement/runs", new { message = "I need 1 item", industryCode = "general", costCentreCode = "MFG-001" }, JsonOptions);
        var json = await RecordedRun.WithAsync(f.Services, JsonDocument.Parse(await ok.Content.ReadAsStringAsync()).RootElement);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal("Recorded", json.GetProperty("governance").GetProperty("audit").GetProperty("registerStatus").GetString());

        await Task.Delay(300); // let any abandoned request finish
        using var c = new Microsoft.Data.Sqlite.SqliteConnection($"Data Source={f.AuditPath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), COUNT(DISTINCT GovernanceDecisionId), SUM(CASE WHEN LatestPersistenceStatus NOT IN ('NotAttempted') THEN 1 ELSE 0 END) FROM GovernanceDecisionRecords";
        using var r = cmd.ExecuteReader();
        Assert.True(r.Read());
        Assert.Equal(r.GetInt64(0), r.GetInt64(1)); // no duplicate ids
        Assert.Equal(0, r.IsDBNull(2) ? 0 : r.GetInt64(2)); // no row stuck half way (no ledger writer exists)
        Assert.InRange(r.GetInt64(0), 1, 6);
    }
}
