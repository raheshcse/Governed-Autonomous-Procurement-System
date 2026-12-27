namespace Procurement.Api.Agent;

public static class ProcurementAgentServiceCollectionExtensions
{
    /// <summary>Registers the agent. The provider is chosen by configuration; if it is not configured the API still starts and reports a clear error per request.</summary>
    public static IServiceCollection AddProcurementAgent(this IServiceCollection services, IConfiguration configuration)
    {
        var options = new ProcurementAgentOptions();
        configuration.GetSection(ProcurementAgentOptions.SectionName).Bind(options);
        var apiKey = ProcurementAgentConfiguration.ResolveApiKey(options, Environment.GetEnvironmentVariable);
        var problem = ProcurementAgentConfiguration.Validate(options, apiKey);

        // Keep the key out of the options object that gets injected around.
        options.ApiKey = null;
        services.AddSingleton(options);
        services.AddSingleton<IConversationContextStore, InMemoryConversationContextStore>();
        services.AddSingleton<IProcurementModel>(sp => problem is null
            ? new MafProcurementModel(ChatClientFactory.CreateOpenAi(options.Model, apiKey!), options, sp.GetService<ILogger<MafProcurementModel>>())
            : new UnconfiguredProcurementModel(problem));
        services.AddScoped<IProposalGovernanceGate, ProposalGovernanceGate>();
        services.AddScoped<IProcurementRunService, ProcurementRunService>();
        return services;
    }
}
