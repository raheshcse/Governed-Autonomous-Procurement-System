using System.Globalization;
using AuditLedger.Format;

namespace Procurement.AuditLedgerWriter;

/// <summary>
/// Follows the verifier's numbered reports and remembers which properties of the ledger were found bad and not yet found good again. Reports are never changed after they are
/// written, so each is read once. "latest.json" is only a copy that is written afterwards: it can be old or missing, and one folder may hold reports about several ledgers.
/// The chain of reports is checked by the verifier and the operator tool, not here. What was learned is kept with the custody files: a restart, or losing the reports, forgets no stop.
/// </summary>
internal sealed class ReportWatch(LedgerCustody? custody = null)
{
    private readonly Dictionary<string, string> _stops = new(StringComparer.Ordinal); // property -> "headline status|start time" of the latest report that stopped it
    private string _source = string.Empty;
    private int _read;
    private string _lastSha = string.Empty; // of the report with the number _read
    private string _lastStarted = string.Empty; // the latest start time of all reports read so far
    private bool _loaded = custody is null;

    /// <summary>A stop that is known from before although no report path is set now.</summary>
    public string? KnownStop(string ledgerId)
    {
        Load();
        return _source.EndsWith("|" + ledgerId, StringComparison.Ordinal) ? Worst() : null;
    }

    private void Load()
    {
        if (!_loaded && custody!.ReportState() is { } state)
        {
            (_source, _read, _lastSha, _lastStarted) = (state.Source, state.Read, state.LastSha256, state.LastStartedAt);
            foreach (var (property, status) in state.Stops)
            {
                _stops[property] = status;
            }
        }

        _loaded = true;
    }

    private string? Worst() => _stops.Values.Select(v => v.Split('|')[0]).OrderBy(s => s is "INVALID" ? 0 : s is "CHECKPOINT_MISMATCH" ? 1 : 2).FirstOrDefault();

    /// <summary>Null = nothing stops the writer. Throws when a report cannot be read or reports have disappeared; the caller must then stop.</summary>
    public string? StopReason(string configured, string ledgerId)
    {
        Load();
        var before = Known();
        try
        {
            Follow(configured, ledgerId);
        }
        finally
        {
            // Also when a later report cannot be read: what the earlier ones said is known, and must survive a restart.
            if (before != Known())
            {
                custody?.SaveReportState(new ReportState(_source, _read, _lastSha, _lastStarted, _stops));
            }
        }

        return Worst();
    }

    private (string, int, string, string, string) Known() => (_source, _read, _lastSha, _lastStarted, string.Join(',', _stops.OrderBy(s => s.Key, StringComparer.Ordinal)));

    private void Follow(string configured, string ledgerId)
    {
        var folder = Path.GetDirectoryName(Path.GetFullPath(configured))!;
        var numbered = string.Equals(Path.GetFileName(configured), "latest.json", StringComparison.OrdinalIgnoreCase) && Directory.Exists(folder)
            ? Directory.EnumerateFiles(folder, ReportChain.Prefix + "*.json").Where(f => f.EndsWith(".json", StringComparison.OrdinalIgnoreCase)).Select(f => (Number: NumberOf(f), Path: f)).OrderBy(f => f.Number).ToList()
            : [];
        if (_source != folder + "|" + ledgerId)
        {
            Forget(folder + "|" + ledgerId, keepStops: _source.EndsWith("|" + ledgerId, StringComparison.Ordinal)); // another folder for the same ledger is not a clean slate
        }

        if (numbered.Count == 0)
        {
            if (_read > 0)
            {
                throw new IOException("Reports that were there before are gone.");
            }

            if (File.Exists(configured))
            {
                Take(configured, ledgerId); // a single file, looked at each time. It releases only what it checked itself
            }

            return;
        }

        if (_read > 0 && (numbered.FirstOrDefault(f => f.Number == _read).Path is not { } last || Hashing.Sha256Hex(DurableFile.ReadShared(last)) != _lastSha))
        {
            // This is not the row of reports that was read before: files were lost, restored or numbered anew. Known stops stay. Going on needs a report that is newer than all that were
            // read; then the whole row is read again from its beginning, so that no number is taken for one that was seen.
            if (string.CompareOrdinal(StartedAt(numbered[^1].Path), _lastStarted) <= 0)
            {
                throw new IOException("Reports that were there before are gone.");
            }

            _read = 0;
        }

        foreach (var (number, path) in numbered.Where(f => f.Number > _read))
        {
            Take(path, ledgerId);
            (_read, _lastSha) = (number, Hashing.Sha256Hex(DurableFile.ReadShared(path)));
            var started = StartedAt(path);
            _lastStarted = string.CompareOrdinal(started, _lastStarted) > 0 ? started : _lastStarted;
        }
    }

    /// <summary>In the fixed form of all times here, so that later times sort later. A report without one counts as the oldest.</summary>
    private static string StartedAt(string path) => StartedAt(StrictJson.ParseObject(DurableFile.ReadShared(path)));

    private static string StartedAt(Dictionary<string, object?> report)
    {
        try
        {
            return report.GetValueOrDefault("startedAt") is string s ? Times.Text(Times.Parse(s)) : string.Empty;
        }
        catch (FormatException)
        {
            throw new StrictFormatException("VER_REPORT_HISTORY_UNAVAILABLE"); // such a report is as good as one that cannot be read
        }
    }

    private static int NumberOf(string path) =>
        int.TryParse(Path.GetFileNameWithoutExtension(path)[ReportChain.Prefix.Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n) ? n : throw new StrictFormatException("VER_REPORT_HISTORY_UNAVAILABLE");

    private void Take(string path, string ledgerId)
    {
        var report = StrictJson.ParseObject(DurableFile.ReadShared(path));
        if (report["ledgerId"] as string != ledgerId)
        {
            return;
        }

        var started = StartedAt(report);

        // A report that does not say what it checked can stop the writer but never release it.
        var errors = (report.GetValueOrDefault("findings") as List<object?> ?? []).Select(f => (Dictionary<string, object?>)f!).Where(f => f["severity"] is "ERROR").Select(f => (Code: (string)f["code"]!, Property: (string)f["property"]!)).ToList();
        var coverage = report.ContainsKey("findings") && report.GetValueOrDefault("coverage") is Dictionary<string, object?> c ? c : [];
        foreach (var property in _stops.Where(s => string.CompareOrdinal(started, s.Value.Split('|')[1]) > 0).Select(s => s.Key).Where(p => coverage.GetValueOrDefault(p) is "CHECKED" && errors.All(e => e.Property != p)).ToList())
        {
            _stops.Remove(property);
        }

        if (report["blocksAppend"] is false)
        {
            return;
        }

        var status = report["overallStatus"] as string ?? "UNKNOWN";
        var bad = errors.Where(e => Codes.StopsAppends(e.Code)).Select(e => e.Property).Distinct(StringComparer.Ordinal).ToList();
        foreach (var property in bad.Count > 0 ? bad : [Property.File])
        {
            var since = _stops.TryGetValue(property, out var known) && string.CompareOrdinal(known.Split('|')[1], started) > 0 ? known.Split('|')[1] : started;
            _stops[property] = status + "|" + since; // only a report that started after this one can release it: an old good report proves nothing about a later problem
        }
    }

    private void Forget(string source, bool keepStops)
    {
        if (!keepStops)
        {
            _stops.Clear();
        }

        (_source, _read, _lastSha, _lastStarted) = (source, 0, string.Empty, string.Empty);
    }
}
