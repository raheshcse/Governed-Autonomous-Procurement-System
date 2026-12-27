using System.Diagnostics;
using Procurement.Api.GovernanceAudit;
using Procurement.Core.Audit;
using Procurement.Governance.Policies;

namespace Procurement.Api.Tests.GovernanceAudit;

/// <summary>
/// Phase 2, owner instruction 3: the audit statuses (register status, ledger persistence status, completeness, plus the two constant facts) and every row of the
/// status table in Phase-1B R2 Section 5. No real ledger exists: a hand-written fake writer returns each possible ledger result. T2-02, T2-03, T2-10 to T2-12, T2-19, T2-21 to T2-24.
/// </summary>
public class AuditStatusTests
{
    private static GovernanceAuditOptions Fast() => new() { TotalLimit = TimeSpan.FromSeconds(2), RegisterLimit = TimeSpan.FromSeconds(1) };

    private static GovernanceAuditRecorder Recorder(FakeRegister register, FakeWriter? writer = null, GovernanceAuditOptions? options = null) =>
        new(register, options ?? Fast(), new GovernancePolicyOptions(), writer);

    private static async Task<GovernanceAuditInput> InputAsync(string? id = null)
    {
        var decision = await Decisions.EvaluateAsync();
        return new GovernanceAuditInput(id ?? Guid.NewGuid().ToString("D"), decision.RunId, decision);
    }

    // ---------- Phase 2: no writer ----------

    [Fact]
    public async Task With_no_writer_the_decision_is_registered_and_the_response_never_claims_a_ledger_record()
    {
        var register = new FakeRegister();
        var input = await InputAsync();

        var status = await Recorder(register).RecordAsync(input);

        Assert.Equal(RegisterStatus.Recorded, status.Register);
        Assert.Equal(LedgerPersistenceStatus.NotAttempted, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.NotPersisted, status.Completeness);
        Assert.Equal(AuditReasonCodes.WriterNotConfigured, status.ReasonCode);
        Assert.Equal("NotVerified", status.IntegrityStatus);
        Assert.Equal("NotCheckpointed", status.CheckpointStatus);
        Assert.Equal(input.GovernanceDecisionId, status.GovernanceDecisionId);
        var row = Assert.Single(register.Rows);
        Assert.Equal(GovernanceRecordKind.Evaluated, row.RecordKind);
        Assert.Equal("Allowed", row.GovernanceOutcome);
        Assert.Equal(LedgerPersistenceStatus.NotAttempted, row.LatestPersistenceStatus);
        Assert.NotNull(row.PreparedRecords);
        Assert.NotNull(row.PolicyConfigurationHash);
        Assert.Equal(GovernancePolicyConfigurationHasher.Compute(new GovernancePolicyOptions()), row.PolicyConfigurationHash);
    }

    [Fact]
    public async Task The_register_row_holds_the_evaluation_time_not_the_save_time()
    {
        var register = new FakeRegister();
        var input = await InputAsync();

        await Recorder(register).RecordAsync(input);

        var row = Assert.Single(register.Rows);
        Assert.Equal(input.Decision!.EvaluatedAt.ToUniversalTime(), row.EvaluatedAt);
        Assert.True(row.RecordedAt >= row.EvaluatedAt);
        Assert.Equal(input.Decision.SealedProposalHash, row.SealedProposalHash);
    }

    // ---------- the register fails (F1, F2) ----------

    [Fact]
    public async Task A_register_that_cannot_save_gives_NotRecorded_and_the_writer_is_never_called()
    {
        var register = new FakeRegister { OnRecord = _ => Task.FromResult(new RegisterResult(RegisterOutcome.Unavailable, null, AuditReasonCodes.RegisterUnavailable)) };
        var writer = new FakeWriter();

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(RegisterStatus.NotRecorded, status.Register);
        Assert.Equal(LedgerPersistenceStatus.NotAttempted, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.NotPersisted, status.Completeness);
        Assert.Equal(AuditReasonCodes.RegisterUnavailable, status.ReasonCode);
        Assert.Equal(0, writer.Calls);
        Assert.Empty(register.Rows);
    }

    [Fact]
    public async Task A_register_that_is_too_slow_gives_Unconfirmed_within_the_limit_and_the_writer_is_never_called()
    {
        var register = new FakeRegister { OnRecord = _ => new TaskCompletionSource<RegisterResult>().Task /* never answers */ };
        var writer = new FakeWriter();
        var clock = Stopwatch.StartNew();

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Took {clock.ElapsedMilliseconds} ms.");
        Assert.Equal(RegisterStatus.Unconfirmed, status.Register);
        Assert.Equal(AuditCompletenessStatus.Unconfirmed, status.Completeness);
        Assert.Equal(AuditReasonCodes.RegisterUnconfirmed, status.ReasonCode);
        Assert.Equal(LedgerPersistenceStatus.NotAttempted, status.Persistence);
        Assert.Equal(0, writer.Calls);
    }

    [Fact]
    public async Task A_register_that_throws_never_makes_the_recorder_throw_and_the_exception_text_is_not_reported()
    {
        var register = new FakeRegister { ThrowOnRecord = true };
        var writer = new FakeWriter();

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(RegisterStatus.NotRecorded, status.Register);
        Assert.Equal(AuditReasonCodes.RecorderUnavailable, status.ReasonCode);
        Assert.DoesNotContain("secret", GovernanceAuditSummary.From(status).Notice);
        Assert.Equal(0, writer.Calls);
    }

    [Fact]
    public async Task The_recorder_does_not_use_the_callers_cancellation_token()
    {
        var register = new FakeRegister();

        await Recorder(register).RecordAsync(await InputAsync());

        Assert.All(register.TokensSeen, t => Assert.False(t.CanBeCanceled));
        Assert.Single(typeof(IGovernanceAuditRecorder).GetMethod(nameof(IGovernanceAuditRecorder.RecordAsync))!.GetParameters()); // the input only, no token
    }

    [Fact]
    public async Task A_record_that_cannot_be_built_safely_is_still_registered_but_without_a_template_and_no_ledger_attempt_is_made()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter();
        var decision = await Decisions.EvaluateAsync();
        var input = new GovernanceAuditInput(Guid.NewGuid().ToString("D"), decision.RunId, decision with { Conditions = decision.Conditions.Take(5).ToArray() });

        var status = await Recorder(register, writer).RecordAsync(input);

        Assert.Equal(RegisterStatus.Recorded, status.Register);
        Assert.Equal(LedgerPersistenceStatus.NotAttempted, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.NotPersisted, status.Completeness);
        Assert.Equal(AuditReasonCodes.RecordContractInvalid, status.ReasonCode);
        var row = Assert.Single(register.Rows);
        Assert.Null(row.PreparedRecords);
        Assert.Null(row.PreparedRecordsHash);
        Assert.Equal(0, writer.Calls);
    }

    // ---------- the five ledger results seen by the recorder (T2-21 to T2-24) ----------

    [Fact]
    public async Task A_writer_that_confirms_all_records_gives_Persisted_but_never_Complete()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter();
        var input = await InputAsync();

        var status = await Recorder(register, writer).RecordAsync(input);

        Assert.Equal(RegisterStatus.Recorded, status.Register);
        Assert.Equal(LedgerPersistenceStatus.Persisted, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.PersistedCheckpointPending, status.Completeness);
        Assert.NotEqual(AuditCompletenessStatus.Complete, status.Completeness);
        Assert.Null(status.ReasonCode);
        Assert.Equal(1, writer.Calls);
        var row = Assert.Single(register.Rows);
        Assert.Equal(LedgerPersistenceStatus.Persisted, row.LatestPersistenceStatus);
        Assert.Equal(LedgerPersistenceStatus.Persisted, row.InitialPersistenceStatus);
        Assert.Equal(1, row.AttemptCount);
    }

    [Fact]
    public async Task A_writer_that_confirms_some_records_gives_Partial()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.Partial, AuditReasonCodes.Partial, 3)) };

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(LedgerPersistenceStatus.Partial, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.Partial, status.Completeness);
        Assert.Equal(AuditReasonCodes.Partial, status.ReasonCode);
        Assert.Equal(LedgerPersistenceStatus.Partial, register.Rows.Single().LatestPersistenceStatus);
    }

    [Fact]
    public async Task A_writer_that_added_nothing_gives_NotPersisted_with_its_reason()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.NotPersisted, AuditReasonCodes.LockTimeout, 0)) };

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(LedgerPersistenceStatus.NotPersisted, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.NotPersisted, status.Completeness);
        Assert.Equal(AuditReasonCodes.LockTimeout, status.ReasonCode);
    }

    [Fact]
    public async Task A_writer_that_does_not_know_gives_Unconfirmed_and_is_called_exactly_once()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(LedgerPersistenceStatus.Unconfirmed, AuditReasonCodes.AppendUnconfirmed, 0)) };

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.Unconfirmed, status.Completeness);
        Assert.Equal(1, writer.Calls); // an uncertain result is never retried inside the request
        Assert.Equal(1, register.Rows.Single().AttemptCount);
    }

    [Theory]
    [InlineData(LedgerPersistenceStatus.NotAttempted)]
    [InlineData(LedgerPersistenceStatus.AttemptPending)]
    public async Task A_writer_that_returns_a_non_final_status_is_treated_as_Unconfirmed(LedgerPersistenceStatus claimed)
    {
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => Task.FromResult(new LedgerWriteResult(claimed, null, 0)) };

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.Unconfirmed, status.Completeness);
    }

    [Fact]
    public async Task A_writer_that_throws_gives_Unconfirmed_and_does_not_make_the_recorder_throw()
    {
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => throw new InvalidOperationException("secret writer failure") };

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.Equal(AuditReasonCodes.AppendUnconfirmed, status.ReasonCode);
        Assert.DoesNotContain("secret", GovernanceAuditSummary.From(status).Notice);
    }

    [Fact]
    public async Task A_writer_that_is_too_slow_gives_Unconfirmed_within_the_limit_and_its_real_result_is_saved_when_it_finishes()
    {
        var release = new TaskCompletionSource<LedgerWriteResult>();
        var register = new FakeRegister();
        var writer = new FakeWriter { Behaviour = () => release.Task };
        var input = await InputAsync();
        var clock = Stopwatch.StartNew();

        var status = await Recorder(register, writer).RecordAsync(input);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(20), $"Took {clock.ElapsedMilliseconds} ms.");
        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.Equal(AuditReasonCodes.AppendUnconfirmed, status.ReasonCode);
        Assert.Equal(LedgerPersistenceStatus.AttemptPending, register.Rows.Single().LatestPersistenceStatus); // not guessed

        release.SetResult(new LedgerWriteResult(LedgerPersistenceStatus.Persisted, null, 7)); // the attempt finishes late
        await WaitUntilAsync(() => register.Rows.Single().LatestPersistenceStatus == LedgerPersistenceStatus.Persisted);

        Assert.Equal(LedgerPersistenceStatus.Persisted, register.Rows.Single().LatestPersistenceStatus);
        Assert.Equal(1, writer.Calls);
    }

    [Fact]
    public async Task A_good_ledger_write_whose_status_cannot_be_saved_is_reported_as_Unconfirmed_and_the_row_stays_AttemptPending()
    {
        var register = new FakeRegister
        {
            OnUpdate = (expected, next) => expected == LedgerPersistenceStatus.AttemptPending
                ? Task.FromResult(new RegisterResult(RegisterOutcome.Unavailable, null, AuditReasonCodes.RegisterUnavailable))
                : null,
        };
        var writer = new FakeWriter();

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.Unconfirmed, status.Completeness);
        Assert.Equal(LedgerPersistenceStatus.AttemptPending, register.Rows.Single().LatestPersistenceStatus);
        Assert.Equal(1, writer.Calls);
    }

    [Fact]
    public async Task If_the_attempt_cannot_be_marked_pending_the_writer_is_not_called()
    {
        var register = new FakeRegister
        {
            OnUpdate = (_, next) => next == LedgerPersistenceStatus.AttemptPending
                ? Task.FromResult(new RegisterResult(RegisterOutcome.Unavailable, null, AuditReasonCodes.RegisterUnavailable))
                : null,
        };
        var writer = new FakeWriter();

        var status = await Recorder(register, writer).RecordAsync(await InputAsync());

        Assert.Equal(0, writer.Calls);
        Assert.Equal(LedgerPersistenceStatus.NotAttempted, status.Persistence);
        Assert.Equal(RegisterStatus.Recorded, status.Register);
    }

    // ---------- evaluation errors ----------

    [Fact]
    public async Task An_evaluation_error_is_registered_as_its_own_kind_and_is_EvaluationIncomplete()
    {
        var register = new FakeRegister();
        var id = Guid.NewGuid().ToString("D");

        var status = await Recorder(register).RecordAsync(new GovernanceAuditInput(id, "run-7", null));

        Assert.Equal(AuditCompletenessStatus.EvaluationIncomplete, status.Completeness);
        Assert.Equal(RegisterStatus.Recorded, status.Register);
        var row = Assert.Single(register.Rows);
        Assert.Equal(GovernanceRecordKind.EvaluationError, row.RecordKind);
        Assert.Null(row.GovernanceOutcome);
        Assert.Null(row.EvaluatedAt);
        Assert.Null(row.SealedProposalHash);
        Assert.Contains("evaluation_error", row.PreparedRecords);
        Assert.DoesNotContain("exception", row.PreparedRecords, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("could not be evaluated", GovernanceAuditSummary.From(status, evaluationFailed: true).Notice);
    }

    // ---------- the completeness calculation (T2-19) ----------

    public static IEnumerable<object[]> AllCombinations() =>
        from r in Enum.GetValues<RegisterStatus>()
        from p in Enum.GetValues<LedgerPersistenceStatus>()
        from failed in new[] { false, true }
        select new object[] { r, p, failed };

    [Theory]
    [MemberData(nameof(AllCombinations))]
    public void Completeness_is_calculated_from_the_facts_and_is_never_Complete(RegisterStatus register, LedgerPersistenceStatus persistence, bool evaluationFailed)
    {
        var completeness = GovernanceAuditStatus.CalculateCompleteness(register, persistence, evaluationFailed);

        Assert.NotEqual(AuditCompletenessStatus.Complete, completeness);
        var expected = evaluationFailed ? AuditCompletenessStatus.EvaluationIncomplete
            : register == RegisterStatus.Unconfirmed ? AuditCompletenessStatus.Unconfirmed
            : persistence switch
            {
                LedgerPersistenceStatus.Persisted => AuditCompletenessStatus.PersistedCheckpointPending,
                LedgerPersistenceStatus.Partial => AuditCompletenessStatus.Partial,
                LedgerPersistenceStatus.Unconfirmed or LedgerPersistenceStatus.AttemptPending => AuditCompletenessStatus.Unconfirmed,
                _ => AuditCompletenessStatus.NotPersisted,
            };
        Assert.Equal(expected, completeness);
    }

    [Fact]
    public void A_pending_attempt_is_shown_as_Unconfirmed()
    {
        var status = GovernanceAuditStatus.Create("id", RegisterStatus.Recorded, LedgerPersistenceStatus.AttemptPending, null, false);

        Assert.Equal(LedgerPersistenceStatus.Unconfirmed, status.Persistence);
        Assert.Equal(AuditCompletenessStatus.Unconfirmed, status.Completeness);
    }

    [Fact]
    public void Persisted_never_reads_as_safe_without_saying_it_is_unverified_and_not_checkpointed()
    {
        var summary = GovernanceAuditSummary.From(GovernanceAuditStatus.Create("id", RegisterStatus.Recorded, LedgerPersistenceStatus.Persisted, null, false));

        Assert.Equal("NotVerified", summary.IntegrityStatus);
        Assert.Equal("NotCheckpointed", summary.CheckpointStatus);
        Assert.Contains("not yet verified or checkpointed", summary.Notice);
    }

    // ---------- the recorder never throws ----------

    [Fact]
    public async Task A_null_input_does_not_throw()
    {
        var status = await Recorder(new FakeRegister()).RecordAsync(null!);

        Assert.Equal(RegisterStatus.NotRecorded, status.Register);
    }

    [Fact]
    public async Task A_recorder_with_nothing_registered_reports_NotRecorded_instead_of_throwing()
    {
        var recorder = new GovernanceAuditRecorder(new EmptyServices());

        var status = await recorder.RecordAsync(await InputAsync());

        Assert.Equal(RegisterStatus.NotRecorded, status.Register);
        Assert.Equal(AuditReasonCodes.RecorderUnavailable, status.ReasonCode);
    }

    [Fact]
    public void Building_the_recorder_does_no_work_and_cannot_fail()
    {
        _ = new GovernanceAuditRecorder(new ThrowingServices()); // the service provider must not even be touched
    }

    private sealed class EmptyServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => null;
    }

    private sealed class ThrowingServices : IServiceProvider
    {
        public object? GetService(Type serviceType) => throw new InvalidOperationException("must not be called when the recorder is built");
    }

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (!condition() && DateTime.UtcNow < until)
        {
            await Task.Delay(20);
        }
    }
}
