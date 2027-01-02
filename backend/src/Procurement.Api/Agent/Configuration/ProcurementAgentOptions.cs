namespace Procurement.Api.Agent;

/// <summary>
/// Settings for the procurement agent, bound from the "ProcurementAgent" configuration section.
/// The API key is NOT stored in appsettings.json. Local Development loads it first from User Secrets:
///   dotnet user-secrets set "ProcurementAgent:ApiKey" "sk-..." --project backend\src\Procurement.Api
/// Environment configuration can supply ProcurementAgent__ApiKey; OPENAI_API_KEY is the legacy fallback.
/// </summary>
public sealed class ProcurementAgentOptions
{
    public const string SectionName = "ProcurementAgent";

    /// <summary>Only "OpenAI" is implemented. The value exists so the provider can be swapped by configuration later.</summary>
    public string Provider { get; set; } = "OpenAI";

    /// <summary>The model name sent to the provider. Change it in configuration, never in code.</summary>
    public string Model { get; set; } = "gpt-5.4-mini";

    /// <summary>Secret. Local User Secrets are preferred; environment configuration is used when no User Secret is set.</summary>
    public string? ApiKey { get; set; }

    /// <summary>How many extra attempts a step gets after malformed model output or a failed validation.</summary>
    public int MaxRetries { get; set; } = 2;

    /// <summary>Hard cap on workflow steps in one run (loop guard).</summary>
    public int MaxWorkflowSteps { get; set; } = 30;

    /// <summary>Hard cap on read-only tool calls in one run.</summary>
    public int MaxToolCalls { get; set; } = 12;

    /// <summary>Time allowed for one model call.</summary>
    public int ModelTimeoutSeconds { get; set; } = 60;
}

/// <summary>Why the agent cannot run, or null when it is configured. Never contains the key itself.</summary>
public static class ProcurementAgentConfiguration
{
    public const string FallbackKeyName = "OPENAI_API_KEY";

    public static string? ResolveApiKey(ProcurementAgentOptions options, Func<string, string?> readFallback, string? userSecretApiKey = null) =>
        !string.IsNullOrWhiteSpace(userSecretApiKey) ? userSecretApiKey.Trim()
        : !string.IsNullOrWhiteSpace(options.ApiKey) ? options.ApiKey!.Trim()
        : readFallback(FallbackKeyName)?.Trim();

    public static string? Validate(ProcurementAgentOptions options, string? apiKey)
    {
        if (!string.Equals(options.Provider, "OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            return $"The provider '{options.Provider}' is not supported. Phase 5 supports only 'OpenAI'.";
        }

        if (string.IsNullOrWhiteSpace(options.Model))
        {
            return "No model is configured. Set ProcurementAgent:Model.";
        }

        if (string.IsNullOrWhiteSpace(apiKey))
        {
            return "The OpenAI API key is not configured. Set it with 'dotnet user-secrets set \"ProcurementAgent:ApiKey\" \"<key>\"' or the OPENAI_API_KEY environment variable, then restart the API.";
        }

        if (options.MaxRetries < 0 || options.MaxRetries > 5)
        {
            return "ProcurementAgent:MaxRetries must be between 0 and 5.";
        }

        if (options.MaxWorkflowSteps < 5 || options.MaxWorkflowSteps > 200)
        {
            return "ProcurementAgent:MaxWorkflowSteps must be between 5 and 200.";
        }

        if (options.MaxToolCalls < 1 || options.MaxToolCalls > 100)
        {
            return "ProcurementAgent:MaxToolCalls must be between 1 and 100.";
        }

        if (options.ModelTimeoutSeconds < 5 || options.ModelTimeoutSeconds > 300)
        {
            return "ProcurementAgent:ModelTimeoutSeconds must be between 5 and 300.";
        }

        return null;
    }
}
