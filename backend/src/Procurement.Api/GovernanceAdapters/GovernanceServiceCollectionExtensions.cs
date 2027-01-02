using Microsoft.Extensions.DependencyInjection.Extensions;
using Procurement.Governance.Execution;
using Procurement.Infrastructure.Orders;
using Procurement.Infrastructure.Suppliers;
using Procurement.Governance.Policies;
using Procurement.Governance.Providers;
using Procurement.Governance.Specifications;
using SuperSemantics.Vsl;
using SuperSemantics.Vsl.Conformance;
using SuperSemantics.Vsl.AgentFramework;

namespace Procurement.Api.GovernanceAdapters;

/// <summary>
/// Phase 6.5 registrations for the VSL procurement governance specification. Nothing here is exposed as an endpoint.
/// Existing registrations (clock, budget provider, stock provider) are not touched; every registration uses TryAdd, so none is duplicated.
/// </summary>
public static class GovernanceServiceCollectionExtensions
{
    /// <summary>The identity the MAF adapter records on every governance denial. It names the governed procurement agent, not a person.</summary>
    public const string GovernanceAgentIdentity = "procurement-agent";

    /// <summary>
    /// Registers: the validated policy options (section "Governance", defaults when absent), the verified and ACTIVATED VSL specification
    /// (singleton, built once), the INV-02 catalogue relevance adapter, the evidence collector and <see cref="ProcurementGovernanceService"/> (scoped,
    /// because the evidence providers are scoped to the request's database context).
    /// An evidence provider that is not registered simply produces unavailable evidence, so its condition fails closed.
    ///
    /// The six VSL gates are compiled by the Microsoft Agent Framework adapter (<see cref="MafAdapter"/>, identity <see cref="GovernanceAgentIdentity"/>),
    /// so every governance denial carries that identity. The adapter is chosen here, in the API; Governance only sees <c>IVslAdapter</c>.
    /// </summary>
    public static IServiceCollection AddProcurementGovernance(this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.TryAddSingleton(_ =>
        {
            var options = configuration.GetSection(GovernancePolicyOptions.SectionName).Get<GovernancePolicyOptions>() ?? new GovernancePolicyOptions();
            options.ThrowIfInvalid();
            return options;
        });

        // Verification and activation are synchronous in effect (their delegates complete immediately), so waiting here cannot deadlock.
        services.TryAddSingleton<Specification>(sp =>
            ProcurementGovernanceSpecification.CreateActivatedAsync(sp.GetRequiredService<GovernancePolicyOptions>()).GetAwaiter().GetResult());

        services.TryAddScoped<IProductRelevanceEvaluator, CatalogueProductRelevanceEvaluator>();
        services.TryAddScoped<ISupplierEvidenceProvider, DbSupplierEvidenceProvider>();
        services.TryAddScoped<ProposalUseScope>();
        services.TryAddScoped<IProposalUseEvidenceProvider, DbProposalUseEvidenceProvider>();
        services.TryAddSingleton<IVslAdapter>(_ => new MafAdapter(GovernanceAgentIdentity));

        services.TryAddScoped(sp => new GovernanceEvidenceCollector(
            sp.GetRequiredService<IGovernanceClock>(),
            sp.GetService<ISupplierEvidenceProvider>(),
            sp.GetService<IProductRelevanceEvaluator>(),
            sp.GetService<IBudgetEvidenceProvider>(),
            sp.GetService<IStockEvidenceProvider>(),
            sp.GetService<IProposalUseEvidenceProvider>()));

        services.TryAddScoped(sp => new ProcurementGovernanceService(
            sp.GetRequiredService<Specification>(),
            sp.GetRequiredService<GovernancePolicyOptions>(),
            sp.GetRequiredService<GovernanceEvidenceCollector>(),
            sp.GetRequiredService<IVslAdapter>()));

        return services;
    }
}
