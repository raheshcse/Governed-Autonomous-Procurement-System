using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Procurement.Core.Audit;
using Procurement.Governance.Models;
using Procurement.Governance.Providers;
using Procurement.Infrastructure.GovernanceAudit;

namespace Procurement.Api.Tests.GovernanceAudit;

/// <summary>
/// T2-28, closed in Phase 2 fix cycle 3 (review finding W-2). The rule under test: a client who disconnects AFTER governance decided still leaves exactly one complete
/// register row; a client who disconnects BEFORE the decision leaves none. Signals are used, not timing, so the moment of cancellation is certain.
/// </summary>
public sealed class HttpCancellationTests : IDisposable
{
    private readonly AuditApiFactory _factory = new();
    private static readonly object Request = new { message = "I need 1 item", industryCode = "general", costCentreCode = "MFG-001" };

    public void Dispose()
    {
        _factory.Dispose();
        _factory.DeleteFolder();
    }

    private sealed class SignallingRegister(IGovernanceDecisionRegister inner) : IGovernanceDecisionRegister
    {
        public TaskCompletionSource<string> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource<RegisterResult> Done { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<RegisterResult> RecordAsync(GovernanceDecisionRecord record, CancellationToken cancellationToken)
        {
            Entered.TrySetResult(record.GovernanceDecisionId);
            await Release.Task;
            var result = await inner.RecordAsync(record, cancellationToken);
            Done.TrySetResult(result);
            return result;
        }

        public Task<RegisterResult> UpdateStatusAsync(string id, LedgerPersistenceStatus expected, LedgerPersistenceStatus next, string? reason, CancellationToken ct) => inner.UpdateStatusAsync(id, expected, next, reason, ct);

        public Task<GovernanceDecisionRecord?> FindAsync(string id, CancellationToken ct) => inner.FindAsync(id, ct);
    }

    private sealed class BlockingStock : IStockEvidenceProvider
    {
        public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task<StockOnHandEvidence?> GetOnHandAsync(int supplierId, int productId, CancellationToken cancellationToken)
        {
            Entered.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled.TrySetResult();
                throw;
            }

            return null;
        }

        public Task<StockReservationEvidence?> GetReservationsAsync(int supplierId, int productId, CancellationToken cancellationToken) => Task.FromResult<StockReservationEvidence?>(null);
    }

    private List<(string Id, string? Outcome, string Kind, string? Prepared)> Rows()
    {
        using var c = new SqliteConnection($"Data Source={_factory.AuditPath};Pooling=False");
        c.Open();
        using var cmd = c.CreateCommand();
        cmd.CommandText = "SELECT GovernanceDecisionId, GovernanceOutcome, RecordKind, PreparedRecords FROM GovernanceDecisionRecords";
        using var r = cmd.ExecuteReader();
        var rows = new List<(string, string?, string, string?)>();
        while (r.Read())
        {
            rows.Add((r.GetString(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetString(2), r.IsDBNull(3) ? null : r.GetString(3)));
        }

        return rows;
    }

    [Fact]
    public async Task A_client_that_disconnects_after_the_decision_still_leaves_exactly_one_complete_row()
    {
        SignallingRegister? register = null;
        _factory.ServiceChanges = s => s.AddSingleton<IGovernanceDecisionRegister>(sp => register ??= new SignallingRegister(
            new DbGovernanceDecisionRegister(sp.GetRequiredService<Microsoft.EntityFrameworkCore.IDbContextFactory<GovernanceAuditDbContext>>())));
        var client = _factory.CreateClient();
        using var cts = new CancellationTokenSource();
        var post = client.PostAsJsonAsync("/api/procurement/runs", Request, cts.Token);
        while (register is null)
        {
            await Task.Delay(5);
        }

        var decisionId = await register.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30)); // governance has decided; the audit step has begun
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => post);
        Assert.Empty(Rows()); // nothing was stored yet, so what follows is written AFTER the client left
        register.Release.SetResult();
        var saved = await register.Done.Task.WaitAsync(TimeSpan.FromSeconds(30));

        Assert.Equal(RegisterOutcome.Saved, saved.Outcome);
        var row = Assert.Single(Rows());
        Assert.Equal(decisionId, row.Id);
        Assert.Equal("Evaluated", row.Kind);
        Assert.NotNull(row.Outcome);
        Assert.Equal(7, JsonDocument.Parse(row.Prepared!).RootElement.GetArrayLength());
    }

    [Fact]
    public async Task A_client_that_disconnects_before_the_decision_leaves_no_row()
    {
        var stock = new BlockingStock();
        _factory.ServiceChanges = s => s.AddScoped<IStockEvidenceProvider>(_ => stock);
        var client = _factory.CreateClient();
        using var cts = new CancellationTokenSource();
        var post = client.PostAsJsonAsync("/api/procurement/runs", Request, cts.Token);
        await stock.Entered.Task.WaitAsync(TimeSpan.FromSeconds(30));

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => post);
        await stock.Cancelled.Task.WaitAsync(TimeSpan.FromSeconds(30)); // the server really saw the disconnect
        await _factory.DisposeAsync(); // the host waits for running requests to end, so nothing can be written later

        Assert.Empty(Rows());
    }
}
