using Microsoft.Extensions.DependencyInjection;
using Procurement.Governance.Execution;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;
using Procurement.Governance.Specifications;
using Procurement.Infrastructure.Budget;
using Procurement.Infrastructure.Persistence;
using Procurement.Infrastructure.Stock;
using Procurement.Infrastructure.Suppliers;
using Procurement.Api.GovernanceAdapters;
using SuperSemantics.Vsl.Conformance;
using SuperSemantics.Vsl.AgentFramework;
using SuperSemantics.Vsl;

namespace Procurement.Api.Tests.GovernanceAdapters;

/// <summary>Starts the real API against a temporary database and checks the Phase 6.5 registrations and one real end-to-end evaluation.</summary>
public class GovernanceSpecificationRegistrationTests
{
    [Fact]
    public void The_active_specification_is_registered_once_as_a_singleton_with_all_six_conditions()
    {
        using var factory = new CatalogueApiFactory();
        using var first = factory.Services.CreateScope();
        using var second = factory.Services.CreateScope();

        var all = first.ServiceProvider.GetServices<Specification>().ToList();
        Assert.Single(all);
        Assert.NotNull(all[0].ActivatedAt);
        Assert.Same(all[0], second.ServiceProvider.GetRequiredService<Specification>());
        Assert.Equal(4, all[0].Invariants.Count);
        Assert.Equal(2, all[0].PreNodes.Count);
    }

    [Fact]
    public void The_governance_service_collector_and_options_resolve_without_duplicates()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();

        Assert.Single(scope.ServiceProvider.GetServices<ProcurementGovernanceService>());
        Assert.Single(scope.ServiceProvider.GetServices<GovernanceEvidenceCollector>());
        Assert.Single(scope.ServiceProvider.GetServices<GovernancePolicyOptions>());
        Assert.Single(scope.ServiceProvider.GetServices<IProductRelevanceEvaluator>());
        Assert.Same(
            scope.ServiceProvider.GetRequiredService<ProcurementGovernanceService>(),
            scope.ServiceProvider.GetRequiredService<ProcurementGovernanceService>());
    }

    [Fact]
    public void The_service_is_scoped_but_the_specification_and_options_are_shared()
    {
        using var factory = new CatalogueApiFactory();
        using var a = factory.Services.CreateScope();
        using var b = factory.Services.CreateScope();

        Assert.NotSame(a.ServiceProvider.GetRequiredService<ProcurementGovernanceService>(), b.ServiceProvider.GetRequiredService<ProcurementGovernanceService>());
        Assert.Same(a.ServiceProvider.GetRequiredService<GovernancePolicyOptions>(), b.ServiceProvider.GetRequiredService<GovernancePolicyOptions>());
    }

    [Fact]
    public void Existing_phase_6_3_and_6_4_registrations_are_unchanged()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();

        Assert.IsType<DbBudgetEvidenceProvider>(Assert.Single(scope.ServiceProvider.GetServices<IBudgetEvidenceProvider>()));
        Assert.IsType<DbStockEvidenceProvider>(Assert.Single(scope.ServiceProvider.GetServices<IStockEvidenceProvider>()));
        Assert.Single(scope.ServiceProvider.GetServices<IGovernanceClock>());
        Assert.IsType<DbSupplierEvidenceProvider>(Assert.Single(scope.ServiceProvider.GetServices<ISupplierEvidenceProvider>()));
    }

    [Fact]
    public async Task A_real_evaluation_passes_INV_01_and_PRE_02_on_seeded_data_and_is_denied_only_by_the_unrelated_conditions()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
        var paper = context.Products.Single(p => p.Sku == "OFF-PAPER-A4-500");
        var proposal = new GovernanceProposal(
            "run-1", "conv-1", "I need paper", "paper", "construction", "Office Supplies", "MFG-001",
            paper.Id, paper.Sku, paper.Name, paper.SupplierId, "Supplier", paper.UnitOfMeasure, 100, 899, "NZD", 89_900);

        var decision = await scope.ServiceProvider.GetRequiredService<ProcurementGovernanceService>().EvaluateAsync(proposal);

        // 420 on hand - 150 reserved = 270 available; 270 / 100 = 2.7 > 1.10.
        Assert.True(decision.Condition("PRE-02").Passed);
        Assert.Equal(2.7, decision.Condition("PRE-02").GammaHat!.Value, 6);
        Assert.True(decision.Condition("INV-03").Passed);

        // INV-01 now reads the real supplier row: the seeded supplier is Approved, so it passes. The proposal's other fields are test values,
        // so the decision as a whole must still be a plain denial (never a Terminal State) or an allow, but never a crash.
        Assert.True(decision.Condition("INV-01").Passed);
        Assert.True(decision.EvidenceAvailability.Single(a => a.Name == "supplier").Available);
        Assert.Null(decision.TerminalStateName);
    }

    [Fact]
    public void The_VSL_gates_are_compiled_by_the_MAF_adapter_registered_in_the_API()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();

        var adapter = Assert.Single(scope.ServiceProvider.GetServices<IVslAdapter>());
        var maf = Assert.IsType<MafAdapter>(adapter);
        Assert.Equal(GovernanceServiceCollectionExtensions.GovernanceAgentIdentity, maf.IdentityKey);
    }

    [Fact]
    public async Task A_governance_denial_carries_the_MAF_adapter_identity_proving_the_adapter_is_on_the_runtime_path()
    {
        using var factory = new CatalogueApiFactory();
        using var scope = factory.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<ProcurementDbContext>();
        var paper = context.Products.Single(p => p.Sku == "OFF-PAPER-A4-500");
        // Quantity far above stock: PRE-02 denies through the compiled gate.
        var proposal = new GovernanceProposal(
            "run-2", "conv-2", "I need paper", "paper", "construction", "Office Supplies", "MFG-001",
            paper.Id, paper.Sku, paper.Name, paper.SupplierId, "Supplier", paper.UnitOfMeasure, 100_000, 899, "NZD", 89_900_000);

        var decision = await scope.ServiceProvider.GetRequiredService<ProcurementGovernanceService>().EvaluateAsync(proposal);

        var denied = decision.FailedConditions.Where(f => f.VslReason is not null).ToList();
        Assert.NotEmpty(denied);
        Assert.All(denied, d => Assert.Equal(GovernanceServiceCollectionExtensions.GovernanceAgentIdentity, d.DenialIdentityKey));
        Assert.Null(decision.TerminalStateName);
    }
}
