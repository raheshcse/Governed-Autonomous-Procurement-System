using Microsoft.Extensions.Configuration.Json;
using Procurement.Api.Orders;
using Procurement.Identity;
using Procurement.Infrastructure.GovernanceAudit;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Operations;

/// <summary>
/// Phase 9: looks at the settings once at start-up and names the ones that are only meant for development. A process that runs as "Production" logs them. With
/// <c>Operations:RequireProductionSettings=true</c> it refuses to start instead.
///
/// An empty list does NOT mean that the system may go to production. It checks settings only. What is missing in the system itself, is in the production readiness assessment.
/// </summary>
public static class ProductionSettings
{
    public const string RequireKey = "Operations:RequireProductionSettings";

    public static IReadOnlyList<string> Problems(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var problems = new List<string>();
        void When(bool bad, string code)
        {
            if (bad)
            {
                problems.Add(code);
            }
        }

        var hosts = configuration["AllowedHosts"];
        When(string.IsNullOrWhiteSpace(hosts) || hosts.Split(';', StringSplitOptions.TrimEntries).Contains("*"), "CFG_ALLOWED_HOSTS_OPEN");
        When(configuration.GetValue("Startup:SeedSampleData", true), "CFG_SAMPLE_DATA_ON");
        When(configuration.GetValue("Startup:ApplyMigrations", true), "CFG_SCHEMA_CHANGES_AT_START");
        When(string.IsNullOrWhiteSpace(configuration.GetConnectionString("Procurement")) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(DatabasePathResolver.EnvironmentVariableName)), "CFG_DATABASE_LOCATION_NOT_SET");
        When(string.IsNullOrWhiteSpace(configuration.GetConnectionString(GovernanceAuditDatabaseLocation.ConnectionStringName)) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(GovernanceAuditDatabaseLocation.EnvironmentVariableName)), "CFG_AUDIT_DATABASE_LOCATION_NOT_SET");
        When(string.IsNullOrWhiteSpace(configuration.GetConnectionString(IdentityDatabaseLocation.ConnectionStringName)) && string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(IdentityDatabaseLocation.EnvironmentVariableName)), "CFG_IDENTITY_DATABASE_LOCATION_NOT_SET");
        When(string.IsNullOrWhiteSpace(configuration[IdentityKeys.FolderSetting]), "CFG_IDENTITY_KEY_FOLDER_NOT_SET");
        When(!configuration.GetValue("GovernanceAudit:Ledger:Enabled", false), "CFG_LEDGER_WRITER_OFF");
        When(string.IsNullOrWhiteSpace(configuration["GovernanceAudit:Ledger:VerifierReportPath"]), "CFG_VERIFIER_REPORT_NOT_USED");
        When(string.IsNullOrWhiteSpace(configuration["GovernanceAudit:Incidents:LogPath"]), "CFG_INCIDENT_LOG_OFF");
        When(string.IsNullOrWhiteSpace(configuration[OrderSettings.LedgerPathKey]), "CFG_ORDER_LEDGER_LOCATION_NOT_SET");
        When(string.IsNullOrWhiteSpace(configuration[OrderSettings.KeyFolderKey]), "CFG_ORDER_KEY_FOLDER_NOT_SET");
        When(!CheckpointIsApart(configuration), "CFG_ORDER_CHECKPOINT_NOT_APART");
        When(configuration.GetSection("Logging").AsEnumerable().Any(p => p.Value is not null && p.Key.Contains(":LogLevel:", StringComparison.OrdinalIgnoreCase)
            && (p.Value.Equals("Trace", StringComparison.OrdinalIgnoreCase) || p.Value.Equals("Debug", StringComparison.OrdinalIgnoreCase) || p.Value is "0" or "1")), "CFG_LOGS_TOO_DETAILED");
        When(KeyIsInASettingsFile(configuration), "CFG_API_KEY_IN_SETTINGS_FILE");
        return problems;
    }

    /// <summary>Called before anything else is started. Throws when the settings are required to be suitable and are not.</summary>
    public static void Check(IConfiguration configuration, IHostEnvironment environment, ILogger logger)
    {
        var required = configuration.GetValue(RequireKey, false);
        if (!required && !environment.IsProduction())
        {
            return;
        }

        var problems = Problems(configuration);
        if (problems.Count == 0)
        {
            return;
        }

        var codes = string.Join(", ", problems);
        if (required)
        {
            throw new InvalidOperationException($"The application does not start, because {RequireKey} is on and these settings are not suitable: {codes}.");
        }

        OperationalLog.ProductionSettings(logger, codes);
    }

    /// <summary>
    /// The checkpoint shows that the end of the order ledger was cut off, so losing or replacing one folder must not take both. This compares folders only: whether they are on
    /// different disks or belong to different accounts cannot be seen here.
    /// </summary>
    private static bool CheckpointIsApart(IConfiguration configuration)
    {
        static string Folder(string path) => path.Trim()[..(path.Trim().LastIndexOfAny(['/', '\\']) + 1)]; // the same answer on every system
        return configuration[OrderSettings.CheckpointPathKey] is { } checkpoint && !string.IsNullOrWhiteSpace(checkpoint)
            && !string.Equals(Folder(checkpoint), Folder(configuration[OrderSettings.LedgerPathKey] ?? string.Empty), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>User secrets are a JSON file too, but outside the repository and only for development.</summary>
    private static bool KeyIsInASettingsFile(IConfiguration configuration) =>
        configuration is IConfigurationRoot root && root.Providers.OfType<JsonConfigurationProvider>()
            .Any(p => !string.Equals(p.Source.Path, "secrets.json", StringComparison.OrdinalIgnoreCase)
                && new[] { "ProcurementAgent:ApiKey", "OPENAI_API_KEY" }.Any(k => p.TryGet(k, out var value) && !string.IsNullOrWhiteSpace(value)));
}
