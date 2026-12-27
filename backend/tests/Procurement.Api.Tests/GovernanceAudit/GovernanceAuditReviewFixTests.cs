using Procurement.Api.GovernanceAudit;
using Procurement.Core.Audit;
using Procurement.Governance.Policies;

namespace Procurement.Api.Tests.GovernanceAudit;

/// <summary>
/// Phase 2, fix cycle 1: tests for the corrections that came out of the independent review (value checks, honest status after a slow update, and no trust in a writer's own words).
/// </summary>
public class GovernanceAuditReviewFixTests
{
    private static GovernanceAuditOptions Generous() => new() { TotalLimit = TimeSpan.FromSeconds(2), RegisterLimit = TimeSpan.FromSeconds(1) };

    private static async Task<GovernanceAuditInput> InputAsync(string? runId = null)
    {
        var decision = await Decisions.EvaluateAsync();
        return new GovernanceAuditInput(Guid.NewGuid().ToString("D"), runId ?? decision.RunId, decision);
    }

    private static GovernanceAuditRecorder Recorder(FakeRegister register, FakeWriter? writer = null, GovernanceAuditOptions? options = null) =>
        new(register, options ?? Generous(), new GovernancePolicyOptions(), writer);

    [Theory]
    [InlineData("runId", "abc\n")]
    [InlineData("governanceDecisionId", "id-1\n")]
    [InlineData("sealedProposalHash", "0000000000000000000000000000000000000000000000000000000000000000\n")]
    [InlineData("specificationName", "name\n")]
    [InlineData("costCentre", "MFG-001\n")]
    [InlineData("evaluatedAt", "2026-12-23T01:02:03Z\n")]
    public void A_value_with_a_trailing_new_line_is_refused(string key, string value) =>
        Assert.NotNull(AuditRecordBuilder.CheckValue(key, value));

    [Fact]
    public void A_clean_time_stamp_is_still_accepted() =>
        Assert.Null(AuditRecordBuilder.CheckValue("evaluatedAt", "2026-12-23T01:02:03.1234567Z"));

    [Fact]
    public void A_run_id_that_breaks_the_value_rules_is_not_stored_in_the_register_and_the_template_is_not_trusted()
    {
        var register = new FakeRegister();
        var input = InputAsync("bad run id with spaces\n").GetAwaiter().GetResult();

        var status = Recorder(register).RecordAsync(input).GetAwaiter().GetResult();

        var row = Assert.Single(register.Rows);
        Assert.Null(row.RunId);
        Assert.Null(row.PreparedRecords);
        Assert.Equal(RegisterStatus.Recorded, status.Register);
        Assert.Equal(AuditReasonCodes.RecordContractInvalid, status.ReasonCode);
    }

    [Fact]
    public async Task A_decision_id_that_breaks_the_value_rules_is_not_registered_at_all()
    {
        var register = new FakeRegister();
        var decision = await Decisions.EvaluateAsync();

        var status = await Recorder(register).RecordAsync(new GovernanceAuditInput("bad id\n", decision.RunId, decision));

        Assert.Empty(register.Rows);
        Assert.Equal(RegisterStatus.NotRecorded, status.Register);
    }

    [Fact]
    public async Task A_writer_that_says_Persisted_without_confirming_every_record_is_not_believed()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.Persisted, null, 0)) };

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.NotEqual(LedgerPersistenceStatus.Persisted, status.Persistence);
        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
    }

    [Fact]
    public async Task A_writer_that_confirms_some_records_is_Partial_not_Persisted()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.Persisted, null, 3)) };

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(LedgerPersistenceStatus.Partial, status.Persistence);
    }

    [Fact]
    public async Task A_writer_that_confirms_every_record_is_Persisted()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.Persisted, null, 7)) };

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(LedgerPersistenceStatus.Persisted, status.Persistence);
    }

    [Fact]
    public async Task Free_text_from_a_writer_never_reaches_the_register_or_the_response()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.NotPersisted, "C:\\secret\\path failed", 0)) };

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.True(AuditReasonCodes.IsKnown(status.ReasonCode));
        Assert.DoesNotContain("secret", status.ReasonCode ?? string.Empty);
        Assert.DoesNotContain(register.Rows, r => (r.LastReasonCode ?? string.Empty).Contains("secret", StringComparison.Ordinal));
    }

    [Fact]
    public async Task A_slow_pending_update_gives_Unconfirmed_and_the_writer_is_not_called()
    {
        var register = new FakeRegister
        {
            OnUpdate = (_, next) => next == LedgerPersistenceStatus.AttemptPending ? new TaskCompletionSource<RegisterResult>().Task /* never answers */ : null,
        };
        var writer = new FakeWriter();
        var options = new GovernanceAuditOptions { TotalLimit = TimeSpan.FromMilliseconds(1500), RegisterLimit = TimeSpan.FromMilliseconds(800) };

        var status = await Recorder(register, writer, options).RecordAsync(await InputAsync());

        Assert.Equal(0, writer.Calls);
        Assert.Equal(RegisterStatus.Recorded, status.Register);
        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.NotEqual(AuditReasonCodes.WriterNotConfigured, status.ReasonCode);
    }

    [Fact]
    public async Task A_total_limit_set_far_too_high_is_clamped()
    {
        var register = new FakeRegister { OnRecord = async _ => { await Task.Delay(TimeSpan.FromSeconds(30)); return new RegisterResult(RegisterOutcome.Saved, null, null); } };
        var options = new GovernanceAuditOptions { TotalLimit = TimeSpan.FromHours(1), RegisterLimit = TimeSpan.FromHours(1) };
        var clock = System.Diagnostics.Stopwatch.StartNew();

        var status = await Recorder(register, null, options).RecordAsync(await InputAsync());

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Took {clock.ElapsedMilliseconds} ms.");
        Assert.Equal(RegisterStatus.Unconfirmed, status.Register);
    }
}
