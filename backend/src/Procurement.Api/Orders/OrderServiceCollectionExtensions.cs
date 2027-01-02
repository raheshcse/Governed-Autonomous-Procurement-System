using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Procurement.Api.Agent;
using Procurement.AuditLedgerWriter;

namespace Procurement.Api.Orders;

public static class OrderServiceCollectionExtensions
{
    /// <summary>The order workflow (Phases 11 and 12). Call after the governance, audit and identity registrations.</summary>
    public static IServiceCollection AddOrderWorkflow(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.TryAddSingleton(sp => OrderSettings.From(sp.GetRequiredService<IConfiguration>()));
        services.TryAddSingleton<IOrderSigner>(sp => new OrderSigningKeys(sp.GetRequiredService<OrderSettings>(), sp.GetRequiredService<IDataProtectionProvider>()));
        services.TryAddSingleton(sp =>
        {
            var settings = sp.GetRequiredService<OrderSettings>();
            return new OrderEvidenceLedger(new OrderLedgerSettings(settings.LedgerPath, settings.CheckpointPath, settings.LockTimeout),
                sp.GetRequiredService<IOrderSigner>(), sp.GetRequiredService<TimeProvider>());
        });
        services.TryAddSingleton<OrderDecisionTurn>();
        services.TryAddSingleton<ISimulatedExecutor, SimulatedExecutor>();
        services.AddScoped<RequestCorrelation>();
        services.AddScoped<OrderJournal>();
        services.AddScoped<OrderService>();
        services.AddScoped<OrderQueries>();
        services.AddScoped<OrderEvidenceService>();
        services.AddScoped<LedgerInvestigationService>();
        services.AddScoped<GovernanceCentreService>();
        services.AddScoped<ComplianceReportService>();
        services.AddScoped<RecommendationStore>();
        services.AddScoped<RecommendationEvidence>();
        services.AddScoped<IRecommendationEvidence>(sp => sp.GetRequiredService<RecommendationEvidence>());
        return services;
    }
}
