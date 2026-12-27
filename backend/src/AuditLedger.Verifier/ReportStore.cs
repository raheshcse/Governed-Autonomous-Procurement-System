using System.Text;
using AuditLedger.Format;

namespace AuditLedger.Verifier;

/// <summary>What earlier reports already saw. A later run may never see less.</summary>
public sealed record ReportHistory(long TipSequence, string? TipHash, long HighestCheckpoint, int CheckpointCount, string? LastCheckpointReference, int RegistryVersion);

/// <summary>Stores the verifier's reports. A report is never overwritten.</summary>
public static class ReportStore
{
    public static string LatestPath(string folder) => ReportChain.LatestPath(folder);

    /// <summary>
    /// Null when there is no earlier report for this ledger. Each fact is taken only from a report that really checked it and found nothing wrong with it, so a run with a
    /// worse headline (for example a missing ledger) can never turn a doubtful checkpoint store into the accepted one.
    /// </summary>
    public static ReportHistory? ReadHistory(string folder, string ledgerId)
    {
        ReportHistory? h = null;
        foreach (var r in ReportChain.Load(folder).Where(r => r.Text("ledgerId") == ledgerId))
        {
            h ??= new ReportHistory(-1, null, -1, 0, null, 0);
            var checkpointsGood = r.Coverage(Property.Checkpoint) == "CHECKED" && !r.HasError(Property.Checkpoint);
            var ledgerGood = r.Coverage(Property.Chain) == "CHECKED" && !r.HasError(Property.File, Property.Record, Property.Chain, Property.Checkpoint);
            if (ledgerGood && r.Whole("tipSequence") >= h.TipSequence)
            {
                h = h with { TipSequence = r.Whole("tipSequence"), TipHash = r.Body["tipHash"] as string };
            }

            if (checkpointsGood && ledgerGood && r.Whole("checkpointCount") >= h.CheckpointCount)
            {
                h = h with { HighestCheckpoint = Math.Max(h.HighestCheckpoint, r.Whole("highestCheckpointSequence")), CheckpointCount = (int)r.Whole("checkpointCount"), LastCheckpointReference = r.Body["lastCheckpointReference"] as string ?? h.LastCheckpointReference };
            }

            h = h with { RegistryVersion = Math.Max(h.RegistryVersion, (int)r.Whole("registryVersion")) };
        }

        return h;
    }

    /// <summary>Adds the report. Returns its path. Throws if it cannot be stored: a run whose report is not stored must not be treated as a result.</summary>
    public static string Save(string folder, VerificationReport report)
    {
        Directory.CreateDirectory(folder);
        using var gate = DurableFile.TakeGate(Path.Combine(folder, "reports.gate"), TimeSpan.FromSeconds(10)) ?? throw new IOException("The report store is busy.");
        var last = Directory.EnumerateFiles(folder, ReportChain.Prefix + "*.json").Order(StringComparer.Ordinal).LastOrDefault();
        var number = last is null ? 1 : int.Parse(Path.GetFileNameWithoutExtension(last)[ReportChain.Prefix.Length..], System.Globalization.CultureInfo.InvariantCulture) + 1;
        var bytes = Encoding.ASCII.GetBytes(CanonicalJson.Text(report.ToBody(number, last is null ? null : Hashing.Sha256Hex(DurableFile.ReadShared(last)))));
        var path = ReportChain.PathOf(folder, number);
        var temporary = path + ".tmp"; // a half-written report would make the whole chain unreadable, so it only gets its name when it is complete
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: false);
        DurableFile.Replace(LatestPath(folder), bytes);
        return path;
    }
}
