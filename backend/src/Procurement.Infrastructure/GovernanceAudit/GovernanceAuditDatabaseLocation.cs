using Microsoft.Data.Sqlite;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Infrastructure.GovernanceAudit;

/// <summary>
/// Works out where the decision register's SQLite file lives, and refuses to use the procurement database file.
/// Order: (1) the "GovernanceAudit" connection string if configured; (2) when no procurement connection string is configured,
/// backend/data/governance-audit.db beside the default procurement database; (3) when a procurement connection string IS configured,
/// a sibling file named "[procurement file name without extension].governance-audit.db" in the same folder. Rule 3 means a test or a second
/// installation that points the procurement database somewhere else automatically gets its own audit file, and never writes into backend/data.
/// </summary>
public static class GovernanceAuditDatabaseLocation
{
    public const string ConnectionStringName = "GovernanceAudit";
    public const string DefaultFileName = "governance-audit.db";
    public const string EnvironmentVariableName = "GOVERNANCE_AUDIT_DB_PATH";

    /// <summary>How long SQLite waits for a lock, in seconds. Short on purpose: a locked audit file must give a quick answer, not a 30 second wait.</summary>
    public const int BusyTimeoutSeconds = 1;

    public static string Resolve(string? auditConnectionString, string? procurementConnectionString)
    {
        string connectionString;
        if (!string.IsNullOrWhiteSpace(auditConnectionString))
        {
            connectionString = auditConnectionString;
        }
        else
        {
            var fromEnvironment = Environment.GetEnvironmentVariable(EnvironmentVariableName);
            connectionString = !string.IsNullOrWhiteSpace(fromEnvironment)
                ? $"Data Source={Path.GetFullPath(fromEnvironment)}"
                : $"Data Source={SiblingPath(procurementConnectionString)}";
        }

        var builder = new SqliteConnectionStringBuilder(connectionString);
        if (string.IsNullOrWhiteSpace(builder.DataSource) || builder.DataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase) || builder.Mode == SqliteOpenMode.Memory
            || builder.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The governance audit database must be a file.");
        }

        var auditPath = Path.GetFullPath(builder.DataSource);
        if (procurementConnectionString is not null && SamePath(auditPath, ProcurementPath(procurementConnectionString)))
        {
            throw new InvalidOperationException("The governance audit database must not be the procurement database file.");
        }

        if (procurementConnectionString is null && SamePath(auditPath, Path.GetFullPath(DatabasePathResolver.ResolveDefaultDatabasePath())))
        {
            throw new InvalidOperationException("The governance audit database must not be the procurement database file.");
        }

        builder.DataSource = auditPath;
        if (string.IsNullOrWhiteSpace(auditConnectionString) && procurementConnectionString is not null)
        {
            // A derived audit file follows the procurement connection's pooling choice (tests switch pooling off so temp files can be deleted).
            builder.Pooling = new SqliteConnectionStringBuilder(procurementConnectionString).Pooling;
        }

        if (!connectionString.Contains("Default Timeout", StringComparison.OrdinalIgnoreCase))
        {
            builder.DefaultTimeout = BusyTimeoutSeconds;
        }

        return builder.ToString();
    }

    /// <summary>The file path inside a resolved connection string.</summary>
    public static string FilePath(string resolvedConnectionString) => new SqliteConnectionStringBuilder(resolvedConnectionString).DataSource;

    internal static string DesignTimeConnectionString() =>
        $"Data Source={Path.Combine(Path.GetDirectoryName(DatabasePathResolver.ResolveDefaultDatabasePath())!, DefaultFileName)}";

    private static string SiblingPath(string? procurementConnectionString)
    {
        if (procurementConnectionString is null)
        {
            return Path.Combine(Path.GetDirectoryName(Path.GetFullPath(DatabasePathResolver.ResolveDefaultDatabasePath()))!, DefaultFileName);
        }

        var procurementPath = ProcurementPath(procurementConnectionString);
        var folder = Path.GetDirectoryName(procurementPath)!;
        return Path.Combine(folder, Path.GetFileNameWithoutExtension(procurementPath) + "." + DefaultFileName);
    }

    private static string ProcurementPath(string procurementConnectionString)
    {
        var dataSource = new SqliteConnectionStringBuilder(procurementConnectionString).DataSource;
        if (string.IsNullOrWhiteSpace(dataSource) || dataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The procurement database is not a file, so the governance audit file cannot be placed beside it. Configure the GovernanceAudit connection string.");
        }

        return Path.GetFullPath(dataSource);
    }

    private static bool SamePath(string a, string b) =>
        string.Equals(a, b, OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}
