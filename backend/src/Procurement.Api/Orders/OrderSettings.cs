using Microsoft.Data.Sqlite;
using Procurement.Infrastructure.Persistence;

namespace Procurement.Api.Orders;

/// <summary>
/// Where the order workflow keeps its evidence ledger, the ledger checkpoint and its signing key. By default they are three folders next to the procurement database,
/// each named after it. Settings <c>Orders:Ledger:Path</c>, <c>Orders:Ledger:CheckpointPath</c> and <c>Orders:KeyFolder</c> move them, for example to separate storage.
/// </summary>
public sealed record OrderSettings(string LedgerPath, string CheckpointPath, string KeyFolder, TimeSpan LockTimeout)
{
    public const string LedgerPathKey = "Orders:Ledger:Path";
    public const string CheckpointPathKey = "Orders:Ledger:CheckpointPath";
    public const string KeyFolderKey = "Orders:KeyFolder";
    public const string LockTimeoutKey = "Orders:Ledger:LockTimeout";

    public static OrderSettings From(IConfiguration configuration)
    {
        var connectionString = configuration.GetConnectionString("Procurement") ?? $"Data Source={DatabasePathResolver.ResolveDefaultDatabasePath()}";
        var database = Path.GetFullPath(new SqliteConnectionStringBuilder(connectionString).DataSource);
        var beside = Path.Combine(Path.GetDirectoryName(database)!, Path.GetFileNameWithoutExtension(database));

        string Or(string key, string fallback) => configuration[key] is { } named && !string.IsNullOrWhiteSpace(named) ? Path.GetFullPath(named) : fallback;

        var limit = configuration.GetValue(LockTimeoutKey, TimeSpan.FromSeconds(5));
        if (limit <= TimeSpan.Zero || limit > TimeSpan.FromMinutes(1))
        {
            throw new InvalidOperationException($"{LockTimeoutKey} must be more than 0 and at most 1 minute.");
        }

        return new OrderSettings(
            Or(LedgerPathKey, Path.Combine(beside + ".order-evidence", "ledger.jsonl")),
            Or(CheckpointPathKey, Path.Combine(beside + ".order-checkpoint", "checkpoint.json")),
            Or(KeyFolderKey, beside + ".order-keys"),
            limit);
    }
}
