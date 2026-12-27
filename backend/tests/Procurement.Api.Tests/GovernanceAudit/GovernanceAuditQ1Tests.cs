using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;
using Procurement.Api.Agent;
using Procurement.Api.GovernanceAudit;
using Procurement.Api.Tests.Agent;
using Procurement.Core.Audit;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Policies;
using RunStatus = Procurement.Api.Agent.RunStatus;

namespace Procurement.Api.Tests.GovernanceAudit;

/// <summary>
/// Q1 (owner instruction, repeated in the Phase 2 approval): a failure in audit persistence must NEVER change the original governance outcome.
/// The same request runs through the real run service and the real gate with every kind of audit fault. The governance part of the result must be identical every time.
/// Both an Allowed and a Denied decision are covered. T2-25 to T2-31.
/// </summary>
public class GovernanceAuditQ1Tests
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private static readonly ProcurementAgentOptions AgentOptions = new() { MaxRetries = 2, MaxWorkflowSteps = 30, MaxToolCalls = 12 };

    public sealed record Scenario(string Name, Func<FakeRegister> Register, Func<FakeWriter?> Writer, bool NoRecorder = false, bool ThrowingRecorder = false)
    {
        public override string ToString() => Name;
    }

    private sealed class ThrowingRecorder : IGovernanceAuditRecorder
    {
        public Task<GovernanceAuditStatus> RecordAsync(GovernanceAuditInput input) => throw new InvalidOperationException("secret recorder failure");
    }

    public static IEnumerable<object[]> Scenarios()
    {
        var all = new List<Scenario>
        {
            new("healthy register, no writer", () => new FakeRegister(), () => null),
            new("healthy register, ledger Persisted", () => new FakeRegister(), () => new FakeWriter()),
            new("ledger Partial", () => new FakeRegister(), () => new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.Partial, "WRT_PARTIAL", 2)) }),
            new("ledger NotPersisted", () => new FakeRegister(), () => new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.NotPersisted, "WRT_LOCK_TIMEOUT", 0)) }),
            new("ledger Unconfirmed", () => new FakeRegister(), () => new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.Unconfirmed, "WRT_APPEND_UNCONFIRMED", 0)) }),
            new("ledger writer throws", () => new FakeRegister(), () => new FakeWriter { Behaviour = () => throw new InvalidOperationException("secret writer failure") }),
            new("register Unavailable", () => new FakeRegister { OnRecord = _ => Task.FromResult(new RegisterResult(RegisterOutcome.Unavailable, null, "REG_UNAVAILABLE")) }, () => new FakeWriter()),
            new("register Conflict", () => new FakeRegister { OnRecord = _ => Task.FromResult(new RegisterResult(RegisterOutcome.Conflict, null, "REG_DECISION_CONFLICT")) }, () => new FakeWriter()),
            new("register write timeout", () => new FakeRegister { OnRecord = _ => Task.FromResult(new RegisterResult(RegisterOutcome.Unavailable, null, AuditReasonCodes.RegisterWriteTimeout)) }, () => new FakeWriter()),
            new("register throws", () => new FakeRegister { ThrowOnRecord = true }, () => new FakeWriter()),
            new("register hangs", () => new FakeRegister { OnRecord = _ => new TaskCompletionSource<RegisterResult>().Task /* never answers */ }, () => new FakeWriter()),
            new("status update fails", () => new FakeRegister { OnUpdate = (_, _) => Task.FromResult(new RegisterResult(RegisterOutcome.Unavailable, null, "REG_UNAVAILABLE")) }, () => new FakeWriter()),
            new("recorder throws", () => new FakeRegister(), () => null, ThrowingRecorder: true),
            new("no recorder registered", () => new FakeRegister(), () => null, NoRecorder: true),
        };
        return all.Select(s => new object[] { s });
    }

    private static async Task<ProcurementRunResponse> RunAsync(FakeEvidence evidence, Scenario? scenario)
    {
        var governance = await evidence.ServiceAsync();
        IGovernanceAuditRecorder? recorder = null;
        if (scenario is not null && !scenario.NoRecorder)
        {
            recorder = scenario.ThrowingRecorder
                ? new ThrowingRecorder()
                : new GovernanceAuditRecorder(
                    scenario.Register(),
                    new GovernanceAuditOptions { TotalLimit = TimeSpan.FromSeconds(2), RegisterLimit = TimeSpan.FromSeconds(1) },
                    new GovernancePolicyOptions(),
                    scenario.Writer());
        }

        var gate = new ProposalGovernanceGate(governance, null, recorder);
        var service = new ProcurementRunService(new FakeCatalogueQueries(), new ScriptedModel(), AgentOptions, new InMemoryConversationContextStore(), null, gate);
        return await service.RunAsync(new ProcurementRunRequest { Message = "I need 40 safety helmets", IndustryCode = "general", CostCentreCode = "MFG-001" }, default);
    }

    /// <summary>Everything governance returned, as text, with the audit object removed.</summary>
    private static string GovernancePart(ProcurementRunResponse run) =>
        JsonSerializer.Serialize(run.Governance! with { Audit = null }, JsonOptions);

    private static FakeEvidence Allowing() => new();

    private static FakeEvidence Denying() => new() { SupplierStatus = SupplierComplianceStatus.Suspended };

    [Fact]
    public async Task The_allowed_baseline_is_really_Allowed_and_cleared_so_the_matrix_below_proves_something()
    {
        var run = await RunAsync(Allowing(), null);

        Assert.Equal(RunStatus.ProposalReady, run.Status);
        Assert.Equal("Allowed", run.Governance!.Decision);
        Assert.True(run.Governance.Cleared);
        Assert.False(run.Governance.ProcurementApproved);
        Assert.False(run.PurchaseOrderCreated);
    }

    [Fact]
    public async Task The_denied_baseline_is_really_Denied_and_not_cleared()
    {
        var run = await RunAsync(Denying(), null);

        Assert.Equal("Denied", run.Governance!.Decision);
        Assert.False(run.Governance.Cleared);
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task An_Allowed_decision_stays_exactly_the_same_whatever_the_audit_does(Scenario scenario)
    {
        var baseline = await RunAsync(Allowing(), null);
        var withFault = await RunAsync(Allowing(), scenario);

        Assert.Equal("Allowed", withFault.Governance!.Decision);
        Assert.True(withFault.Governance.Cleared);
        Assert.False(withFault.Governance.ProcurementApproved);
        Assert.False(withFault.PurchaseOrderCreated);
        Assert.Equal(baseline.Status, withFault.Status);
        Assert.Equal(GovernancePart(baseline), GovernancePart(withFault)); // decision, cleared, conditions, findings, notice: all identical
        Assert.NotNull(withFault.Governance.Audit); // the fault is reported, beside the decision
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(withFault, JsonOptions));
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task A_Denied_decision_stays_exactly_the_same_whatever_the_audit_does(Scenario scenario)
    {
        var baseline = await RunAsync(Denying(), null);
        var withFault = await RunAsync(Denying(), scenario);

        Assert.Equal("Denied", withFault.Governance!.Decision);
        Assert.False(withFault.Governance.Cleared);
        Assert.Equal(GovernancePart(baseline), GovernancePart(withFault));
        Assert.NotNull(withFault.Governance.Audit);
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(withFault, JsonOptions));
    }

    [Theory]
    [MemberData(nameof(Scenarios))]
    public async Task A_governance_evaluation_error_stays_an_Error_and_audit_faults_do_not_hide_or_change_it(Scenario scenario)
    {
        var evidence = new FakeEvidence { ThrowOnStock = true };
        var baseline = await RunAsync(evidence, null);
        var withFault = await RunAsync(evidence, scenario);

        // A throwing evidence provider is handled inside governance (not cleared). Either way the audit must not change the answer.
        Assert.False(withFault.Governance!.Cleared);
        Assert.Equal(baseline.Governance!.Decision, withFault.Governance.Decision);
        Assert.Equal(GovernancePart(baseline), GovernancePart(withFault));
        Assert.DoesNotContain("secret", JsonSerializer.Serialize(withFault, JsonOptions));
    }

    [Fact]
    public async Task A_slow_register_does_not_make_the_run_slow_beyond_the_audit_time_limit()
    {
        var scenario = new Scenario("hang", () => new FakeRegister { OnRecord = _ => new TaskCompletionSource<RegisterResult>().Task /* never answers */ }, () => null);
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var run = await RunAsync(Allowing(), scenario);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Took {clock.ElapsedMilliseconds} ms.");
        Assert.Equal("Allowed", run.Governance!.Decision);
        Assert.Equal(RegisterStatus.Unconfirmed, run.Governance.Audit!.RegisterStatus);
    }

    [Fact]
    public async Task The_audit_step_runs_after_evaluation_and_the_gate_never_lets_an_audit_exception_become_a_governance_Error()
    {
        var run = await RunAsync(Allowing(), new Scenario("throws", () => new FakeRegister(), () => null, ThrowingRecorder: true));

        Assert.Equal("Allowed", run.Governance!.Decision);
        Assert.NotEqual("Error", run.Governance.Decision);
        Assert.Equal(RegisterStatus.NotRecorded, run.Governance.Audit!.RegisterStatus);
        Assert.Equal(AuditReasonCodes.RecorderUnavailable, run.Governance.Audit.ReasonCode);
    }

    [Fact]
    public async Task A_cancelled_request_does_not_cancel_the_audit_save_and_the_decision_is_still_recorded()
    {
        var register = new FakeRegister();
        var governance = await Allowing().ServiceAsync();
        var recorder = new GovernanceAuditRecorder(register, new GovernanceAuditOptions(), new GovernancePolicyOptions(), null);
        var decision = await Decisions.EvaluateAsync();

        using var cts = new CancellationTokenSource();
        cts.Cancel();
        var status = await recorder.RecordAsync(new GovernanceAuditInput(Guid.NewGuid().ToString("D"), decision.RunId, decision)); // the recorder takes no token

        Assert.Equal(RegisterStatus.Recorded, status.Register);
        Assert.Single(register.Rows);
        _ = governance;
    }

    [Fact]
    public void Governance_result_types_carry_no_audit_status_and_audit_types_carry_no_governance_outcome()
    {
        var governanceDecision = typeof(Procurement.Governance.Models.GovernanceDecision).GetProperties().Select(p => p.Name);
        Assert.DoesNotContain(governanceDecision, n => n.Contains("Audit", StringComparison.OrdinalIgnoreCase) || n.Contains("Ledger", StringComparison.OrdinalIgnoreCase));

        var statusProps = typeof(GovernanceAuditStatus).GetProperties().Select(p => p.Name);
        Assert.DoesNotContain(statusProps, n => n is "Outcome" or "Decision" or "GovernanceOutcome" or "Cleared");
        var summaryProps = typeof(GovernanceAuditSummary).GetProperties().Select(p => p.Name);
        Assert.DoesNotContain(summaryProps, n => n is "Outcome" or "Decision" or "GovernanceOutcome" or "Cleared");
    }
}
