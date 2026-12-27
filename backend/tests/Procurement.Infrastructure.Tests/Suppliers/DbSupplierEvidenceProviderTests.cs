using Microsoft.EntityFrameworkCore;
using Procurement.Core.Domain.Enums;
using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Specifications;
using Procurement.Infrastructure.Persistence;
using Procurement.Infrastructure.Suppliers;
using static Procurement.Infrastructure.Tests.Stock.StockTestData;

namespace Procurement.Infrastructure.Tests.Suppliers;

/// <summary>Phase 6.5: the database supplier evidence provider (INV-01), on real SQLite built from the real migrations.</summary>
public class DbSupplierEvidenceProviderTests : IDisposable
{
    private readonly SqliteTestDatabase _db = new();

    public void Dispose() => _db.Dispose();

    private static DbSupplierEvidenceProvider SupplierProvider(ProcurementDbContext context, DateTimeOffset? now = null) =>
        new(context, new StockClock(now ?? Now));

    private static async Task SetStatusAsync(ProcurementDbContext context, int supplierId, string status) =>
        await context.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Suppliers\" SET \"ComplianceStatus\" = {status} WHERE \"Id\" = {supplierId}");

    private static async Task<GovernanceDecision> EvaluateAsync(ProcurementDbContext context, int supplier, int product, DateTimeOffset? providerTime = null)
    {
        var options = new GovernancePolicyOptions();
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(options);
        var collector = new GovernanceEvidenceCollector(new StockClock(Now), supplierProvider: SupplierProvider(context, providerTime));
        return await new ProcurementGovernanceService(spec, options, collector).EvaluateAsync(Proposal(supplier, product, 1));
    }

    // ---------- the provider ----------

    [Fact]
    public async Task An_approved_supplier_is_reported_with_its_stored_status_and_the_products_real_supplier()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);

        var evidence = await SupplierProvider(context).GetSupplierEvidenceAsync(supplier, product, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.Equal(supplier, evidence!.SupplierId);
        Assert.Equal(product, evidence.ProductId);
        Assert.Equal(supplier, evidence.ProductSupplierId);
        Assert.Equal(SupplierComplianceStatus.Approved, evidence.ComplianceStatus);
        Assert.Equal(Now, evidence.Metadata!.ObservedAt);
        Assert.StartsWith($"sqlite:Suppliers/{supplier}", evidence.Metadata.Source);
    }

    [Theory]
    [InlineData(SupplierComplianceStatus.Pending)]
    [InlineData(SupplierComplianceStatus.Suspended)]
    [InlineData(SupplierComplianceStatus.Blocked)]
    public async Task An_ineligible_supplier_is_reported_as_is_not_hidden(SupplierComplianceStatus status)
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await SetStatusAsync(context, supplier, status.ToString());

        var evidence = await SupplierProvider(context).GetSupplierEvidenceAsync(supplier, product, CancellationToken.None);

        Assert.Equal(status, evidence!.ComplianceStatus);
    }

    [Fact]
    public async Task An_unknown_supplier_or_product_returns_no_evidence()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        var provider = SupplierProvider(context);

        Assert.Null(await provider.GetSupplierEvidenceAsync(supplier + 999, product, CancellationToken.None));
        Assert.Null(await provider.GetSupplierEvidenceAsync(supplier, product + 999, CancellationToken.None));
    }

    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 0)]
    [InlineData(-1, -1)]
    public async Task Ids_that_are_not_positive_return_no_evidence(int supplier, int product)
    {
        await using var context = _db.CreateContext();
        Assert.Null(await SupplierProvider(context).GetSupplierEvidenceAsync(supplier, product, CancellationToken.None));
    }

    [Fact]
    public async Task A_product_that_belongs_to_another_supplier_reports_its_real_supplier()
    {
        await using var context = _db.CreateContext();
        var (owner, product) = await AddSupplierWithProductAsync(context);
        var other = await AddSupplierAsync(context, "Other Supplier Ltd");

        var evidence = await SupplierProvider(context).GetSupplierEvidenceAsync(other, product, CancellationToken.None);

        Assert.Equal(other, evidence!.SupplierId);
        Assert.Equal(owner, evidence.ProductSupplierId);
        Assert.NotEqual(evidence.SupplierId, evidence.ProductSupplierId);
    }

    [Theory]
    [InlineData("Bogus")]
    [InlineData("approved")]
    [InlineData(" Approved")]
    [InlineData("1")]
    [InlineData("")]
    public async Task An_unrecognised_stored_status_is_reported_as_invalid_never_as_approved(string stored)
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await SetStatusAsync(context, supplier, stored);

        var evidence = await SupplierProvider(context).GetSupplierEvidenceAsync(supplier, product, CancellationToken.None);

        Assert.NotNull(evidence);
        Assert.False(Enum.IsDefined(evidence!.ComplianceStatus));
        Assert.NotEqual(SupplierComplianceStatus.Approved, evidence.ComplianceStatus);
    }

    [Fact]
    public async Task Reading_changes_nothing()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        var trackedBefore = context.ChangeTracker.Entries()
            .Select(entry => (entry.Entity, entry.State))
            .ToArray();

        await SupplierProvider(context).GetSupplierEvidenceAsync(supplier, product, CancellationToken.None);

        Assert.Null(context.Database.CurrentTransaction);
        var trackedAfter = context.ChangeTracker.Entries()
            .Select(entry => (entry.Entity, entry.State))
            .ToArray();
        Assert.Equal(trackedBefore, trackedAfter);
        Assert.False(context.ChangeTracker.HasChanges());

        await using var check = _db.CreateContext();
        Assert.Equal(
            SupplierComplianceStatus.Approved,
            await check.Suppliers.AsNoTracking().Where(s => s.Id == supplier).Select(s => s.ComplianceStatus).SingleAsync());
        Assert.Equal(supplier, await check.Products.AsNoTracking().Where(p => p.Id == product).Select(p => p.SupplierId).SingleAsync());
    }

    [Fact]
    public async Task A_database_failure_propagates_and_is_not_hidden()
    {
        var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        var provider = SupplierProvider(context);
        await context.DisposeAsync();

        await Assert.ThrowsAnyAsync<Exception>(() => provider.GetSupplierEvidenceAsync(supplier, product, CancellationToken.None));
    }

    [Fact]
    public async Task A_cancelled_read_propagates_cancellation()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SupplierProvider(context).GetSupplierEvidenceAsync(supplier, product, cts.Token));
    }

    // ---------- INV-01 through the real governance service ----------

    [Fact]
    public async Task INV_01_passes_for_an_approved_supplier()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);

        var inv01 = (await EvaluateAsync(context, supplier, product)).Condition("INV-01");

        Assert.True(inv01.Passed);
        Assert.Equal(PolicyOutcome.Allowed, inv01.Outcome);
    }

    [Theory]
    [InlineData(SupplierComplianceStatus.Pending)]
    [InlineData(SupplierComplianceStatus.Suspended)]
    [InlineData(SupplierComplianceStatus.Blocked)]
    public async Task INV_01_denies_an_ineligible_supplier_ordinarily(SupplierComplianceStatus status)
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await SetStatusAsync(context, supplier, status.ToString());

        var decision = await EvaluateAsync(context, supplier, product);

        Assert.False(decision.Condition("INV-01").Passed);
        Assert.Equal(PolicyOutcome.Denied, decision.Condition("INV-01").Outcome);
        Assert.Contains(decision.Condition("INV-01").Findings, f => f.Code == "supplier.not_approved");
        Assert.Null(decision.TerminalStateName);
    }

    [Fact]
    public async Task INV_01_fails_closed_for_an_unknown_supplier()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);

        var decision = await EvaluateAsync(context, supplier + 999, product);

        Assert.False(decision.Condition("INV-01").Passed);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, decision.Condition("INV-01").Outcome);
        Assert.False(decision.EvidenceAvailability.Single(a => a.Name == "supplier").Available);
    }

    [Fact]
    public async Task INV_01_fails_closed_when_there_is_no_supplier_provider()
    {
        var options = new GovernancePolicyOptions();
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(options);
        var service = new ProcurementGovernanceService(spec, options, new GovernanceEvidenceCollector(new StockClock(Now)));

        var decision = await service.EvaluateAsync(Proposal(1, 1, 1));

        Assert.False(decision.Condition("INV-01").Passed);
        Assert.Equal(PolicyOutcome.InsufficientEvidence, decision.Condition("INV-01").Outcome);
    }

    [Fact]
    public async Task INV_01_fails_closed_on_a_supplier_identity_mismatch()
    {
        await using var context = _db.CreateContext();
        var (_, product) = await AddSupplierWithProductAsync(context);
        var other = await AddSupplierAsync(context, "Other Supplier Ltd");

        var decision = await EvaluateAsync(context, other, product);

        Assert.False(decision.Condition("INV-01").Passed);
        Assert.Contains(decision.Condition("INV-01").Findings, f => f.Code == "supplier.product_supplier_mismatch");
    }

    [Fact]
    public async Task INV_01_fails_closed_on_an_invalid_stored_status()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        await SetStatusAsync(context, supplier, "Bogus");

        var decision = await EvaluateAsync(context, supplier, product);

        Assert.False(decision.Condition("INV-01").Passed);
        Assert.Contains(decision.Condition("INV-01").Findings, f => f.Code == "supplier.status_invalid");
    }

    [Fact]
    public async Task INV_01_fails_closed_on_stale_evidence()
    {
        await using var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);

        // The provider stamps the evidence one hour before the evaluation time; the freshness limit is 15 minutes.
        var decision = await EvaluateAsync(context, supplier, product, providerTime: Now.AddHours(-1));

        Assert.False(decision.Condition("INV-01").Passed);
        Assert.Contains(decision.Condition("INV-01").Findings, f => f.Code.EndsWith(".stale", StringComparison.Ordinal));
    }

    [Fact]
    public async Task INV_01_fails_closed_on_a_database_failure_without_a_terminal_state()
    {
        var context = _db.CreateContext();
        var (supplier, product) = await AddSupplierWithProductAsync(context);
        var options = new GovernancePolicyOptions();
        var spec = await ProcurementGovernanceSpecification.CreateActivatedAsync(options);
        var service = new ProcurementGovernanceService(spec, options, new GovernanceEvidenceCollector(new StockClock(Now), supplierProvider: SupplierProvider(context)));
        await context.DisposeAsync();

        var decision = await service.EvaluateAsync(Proposal(supplier, product, 1));

        Assert.False(decision.Condition("INV-01").Passed);
        Assert.DoesNotContain(";", decision.EvidenceAvailability.Single(a => a.Name == "supplier").Reason ?? string.Empty);
        Assert.Null(decision.TerminalStateName);
    }
}
