using System.Globalization;
using System.Numerics;

namespace AuditLedger.Format;

/// <summary>One stored verifier report whose place in the chain of reports was checked. It can only come from <see cref="ReportChain.Load"/>.</summary>
public sealed class StoredReport
{
    internal StoredReport(int number, string sha256, IReadOnlyDictionary<string, object?> body) => (Number, Sha256, Body) = (number, sha256, body);

    public int Number { get; }

    public string Sha256 { get; }

    public IReadOnlyDictionary<string, object?> Body { get; }

    public string Text(string key) => (string)Body[key]!;

    public long Whole(string key) => (long)(BigInteger)Body[key]!;

    public DateTimeOffset StartedAt => Times.Parse(Text("startedAt"));

    public IEnumerable<IReadOnlyDictionary<string, object?>> Findings => ((List<object?>)Body["findings"]!).Select(f => (Dictionary<string, object?>)f!);

    public string Coverage(string property) => (string)((Dictionary<string, object?>)Body["coverage"]!)[property]!;

    public bool HasError(params string[] properties) => Findings.Any(f => f["severity"] is "ERROR" && properties.Contains((string)f["property"]!));
}

/// <summary>
/// Reads the numbered report files. Each holds the SHA-256 of the one before, and "latest.json" is a copy of the newest. A changed, missing or renumbered report, or a newest
/// report that disappeared while "latest.json" still names it, makes the whole chain unreadable. The reports are not signed: somebody who can rewrite the whole folder, latest.json
/// included, is not noticed here.
/// </summary>
public static class ReportChain
{
    public const string Prefix = "report-";
    private const string Broken = "VER_REPORT_HISTORY_UNAVAILABLE";
    private static readonly string[] Keys =
    [
        "authenticityStatus", "blocksAppend", "checkpointCount", "coverage", "decisionsChecked", "decisionsInFlight", "endedAt", "findingCount", "findings", "highestCheckpointSequence", "independence", "lastCheckpointReference", "ledgerId",
        "ledgerSha256", "ledgerState", "overallStatus", "previousReportSha256", "profile", "qualifiers", "registryVersion", "reportNumber", "reportVersion", "sizeBytes", "startedAt", "statement", "tipHash", "tipSequence", "unwitnessedEntries",
        "verifier", "verifierBuild",
    ];

    public static string LatestPath(string folder) => Path.Combine(folder, "latest.json");

    public static string PathOf(string folder, int number) => Path.Combine(folder, $"{Prefix}{number.ToString("D8", CultureInfo.InvariantCulture)}.json");

    /// <summary>There are reports but no "latest.json". Either the verifier died right after its first report, or somebody removed the newest report and the copy together.</summary>
    public static bool LatestIsMissing(string folder) => Directory.Exists(folder) && Directory.EnumerateFiles(folder, Prefix + "*.json").Any() && !File.Exists(LatestPath(folder));

    public static IReadOnlyList<StoredReport> Load(string folder)
    {
        var list = new List<StoredReport>();
        if (!Directory.Exists(folder))
        {
            return list;
        }

        foreach (var file in Directory.EnumerateFiles(folder, Prefix + "*.json").Order(StringComparer.Ordinal))
        {
            var bytes = DurableFile.ReadShared(file);
            var report = Read(bytes);
            if (Path.GetFileName(file) != Path.GetFileName(PathOf(folder, list.Count + 1)) || report.Number != list.Count + 1 || (report.Body["previousReportSha256"] as string) != (list.Count > 0 ? list[^1].Sha256 : null))
            {
                throw new StrictFormatException(Broken);
            }

            list.Add(report);
        }

        if (File.Exists(LatestPath(folder)))
        {
            // It may be one behind if the verifier died between the two writes, but it can never name a report that is not there.
            var latest = Read(DurableFile.ReadShared(LatestPath(folder)));
            if (latest.Number > list.Count || list[latest.Number - 1].Sha256 != latest.Sha256)
            {
                throw new StrictFormatException(Broken);
            }
        }
        else if (list.Count > 1)
        {
            throw new StrictFormatException(Broken);
        }

        return list;
    }

    /// <summary>Every field is read once here, so a report that is accepted can be used later without surprises.</summary>
    private static StoredReport Read(byte[] bytes)
    {
        try
        {
            var map = StrictJson.ParseObject(bytes);
            var r = new StoredReport((int)(BigInteger)map["reportNumber"]!, Hashing.Sha256Hex(bytes), map);
            if (map.Count != Keys.Length || Keys.Any(k => !map.ContainsKey(k)) || r.Number < 1 || r.Whole("findingCount") != r.Findings.Count() || r.StartedAt == default || map["blocksAppend"] is not bool
                || r.Findings.Any(f => f["code"] is not string || f["property"] is not string || f["severity"] is not string) || new[] { "overallStatus", "authenticityStatus", "ledgerId", "profile", "ledgerSha256" }.Any(k => map[k] is not string)
                || new[] { "tipSequence", "checkpointCount", "highestCheckpointSequence", "registryVersion", "sizeBytes" }.Any(k => map[k] is not BigInteger) || r.Coverage(Property.Checkpoint) is null || r.Coverage(Property.Chain) is null
                || map["lastCheckpointReference"] is not (null or string) || map["tipHash"] is not (null or string))
            {
                throw new StrictFormatException(Broken);
            }

            return r;
        }
        catch (Exception ex) when (ex is KeyNotFoundException or InvalidCastException or NullReferenceException or OverflowException or FormatException or ArgumentException)
        {
            throw new StrictFormatException(Broken);
        }
    }
}
