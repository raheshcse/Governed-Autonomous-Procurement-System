using Microsoft.Data.Sqlite;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Identity;

/// <summary>
/// Where the accounts' SQLite file lives. The same order as for the governance register: (1) the "Identity" connection string; (2) the IDENTITY_DB_PATH environment variable; (3) beside the
/// procurement database: backend/data/identity.db, or "[name].identity.db" when a procurement connection string is configured. It is never the procurement file.
/// </summary>
public static class IdentityDatabaseLocation
{
    public const string ConnectionStringName = "Identity";
    public const string EnvironmentVariableName = "IDENTITY_DB_PATH";
    public const string DefaultFileName = "identity.db";

    public static string Resolve(string? identityConnectionString, string? procurementConnectionString)
    {
        var procurement = string.IsNullOrWhiteSpace(procurementConnectionString) ? null : new SqliteConnectionStringBuilder(procurementConnectionString);
        var procurementPath = Path.GetFullPath(procurement?.DataSource ?? DatabasePathResolver.ResolveDefaultDatabasePath());
        var fromEnvironment = Environment.GetEnvironmentVariable(EnvironmentVariableName);
        var result = !string.IsNullOrWhiteSpace(identityConnectionString)
            ? new SqliteConnectionStringBuilder(identityConnectionString)
            : new SqliteConnectionStringBuilder
            {
                DataSource = !string.IsNullOrWhiteSpace(fromEnvironment) ? fromEnvironment
                    : Path.Combine(Path.GetDirectoryName(procurementPath)!, procurement is null ? DefaultFileName : Path.GetFileNameWithoutExtension(procurementPath) + "." + DefaultFileName),
                Pooling = procurement?.Pooling ?? true,
            };
        if (string.IsNullOrWhiteSpace(result.DataSource) || result.Mode == SqliteOpenMode.Memory || result.DataSource.Contains(":memory:", StringComparison.OrdinalIgnoreCase)
            || result.DataSource.StartsWith("file:", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The identity database must be a file.");
        }

        result.DataSource = Path.GetFullPath(result.DataSource);
        if (string.Equals(result.DataSource, procurementPath, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("The identity database must not be the procurement database file.");
        }

        return result.ToString();
    }
}
