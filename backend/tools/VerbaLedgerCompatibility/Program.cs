using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using SuperSemantics.Vsl;
using VerbaLedgerCompatibility;

// Child-process modes, used by the multi-process scenarios below.
if (args is ["child-write", var childPath, var childCount, var childName])
{
    var childLedger = new VerbaLedger(new JsonlLedgerStore(childPath));
    for (var i = 0; i < int.Parse(childCount); i++) childLedger.Write(LedgerEntryType.Monitor, childName, decisionId: $"{childName}-{i}");
    return 0;
}

if (args is ["child-hold-sdk-lock", var sdkLockPath])
{
    // Takes the same operating-system lock the SDK takes (a byte-range lock on Windows, an exclusive flock elsewhere).
    using var held = new FileStream(sdkLockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, OperatingSystem.IsWindows() ? FileShare.ReadWrite | FileShare.Delete : FileShare.None);
    if (OperatingSystem.IsWindows()) { if (held.Length == 0) { held.WriteByte(0); held.Flush(); } held.Lock(0, 1); }
    Console.WriteLine("HELD");
    Thread.Sleep(Timeout.Infinite);
}

if (args is ["child-hold-gate", var gateToHold])
{
    using var held = new FileStream(gateToHold, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
    Console.WriteLine("HELD");
    Thread.Sleep(Timeout.Infinite);
}

var root = Directory.CreateTempSubdirectory("verbaledger-compat-").FullName;
var output = args is ["--out", var o, ..] ? Path.GetFullPath(o) : Path.Combine(root, "results.md");
var vectors = args is [_, _, "--vectors", var v] ? v : null;
var rows = new List<(string Id, string Question, string Observed, string Verdict)>();
var unexpected = 0;

string NewFile(string name) => Path.Combine(root, name + ".jsonl");
VerbaLedger Open(string path, bool fsync = false) => new(new JsonlLedgerStore(path, fsync));
void Fill(VerbaLedger ledger, int count) { for (var i = 0; i < count; i++) ledger.Write(LedgerEntryType.Monitor, "test-writer", decisionId: $"d-{i}", payload: new Dictionary<string, object?> { ["n"] = i }); }
string Attempt(Action action) { try { action(); return "no exception"; } catch (Exception e) { return e.GetType().Name; } }

// expected = what the source code and Phase 7.3.2 lead us to expect. A difference is a finding to investigate, not something to hide.
void Record(string id, string question, bool asExpected, string observed)
{
    if (!asExpected) unexpected++;
    rows.Add((id, question, observed, asExpected ? "AS EXPECTED" : "DIFFERENT - INVESTIGATE"));
    Console.WriteLine($"{(asExpected ? "ok  " : "DIFF")} {id} {question} -> {observed}");
}

void Run(string id, string question, Func<(bool, string)> scenario)
{
    try { var (ok, seen) = scenario(); Record(id, question, ok, seen); }
    catch (Exception e) { Record(id, question, false, $"scenario threw {e.GetType().Name}: {e.Message}"); }
}

Process Child(params string[] childArgs)
{
    var info = new ProcessStartInfo(Environment.ProcessPath!) { RedirectStandardOutput = true, UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(Environment.ProcessPath!).Equals("dotnet", StringComparison.OrdinalIgnoreCase)) info.ArgumentList.Add(typeof(ChainCheck).Assembly.Location);
    foreach (var a in childArgs) info.ArgumentList.Add(a);
    return Process.Start(info)!;
}

(bool, string) Verified(string path, int count)
{
    var own = ChainCheck.File(path);
    var sdk = Open(path).VerifyIntegrity();
    return (own.Ok && sdk && own.Entries == count, $"{own.Entries} of {count} entries; SDK verify={sdk}; separate check={(own.Ok ? "ok" : own.Problem)}");
}

// Used once, on Linux, to make fixtures/linux-dotnet10.jsonl.b64 (base64, so Git line-ending changes cannot break it).
if (args is ["make-fixture", var fixturePath]) { var p = NewFile("fixture"); Fill(Open(p), 11); Open(p).Write(LedgerEntryType.Monitor, "linux", payload: new Dictionary<string, object?> { ["text"] = "Te Whanganui-a-Tar\u0101 \U0001F33F", ["small"] = 1e-7, ["whole"] = 2.0 }); File.WriteAllText(fixturePath, Convert.ToBase64String(File.ReadAllBytes(p))); return 0; }

// ---- A. Basic behaviour ----
Run("A1", "Append 50 entries and verify", () => { var p = NewFile("a1"); Fill(Open(p), 50); return Verified(p, 50); });
Run("A2", "Reopen in a new instance and continue the chain", () => { var p = NewFile("a2"); Fill(Open(p), 5); Fill(Open(p), 5); return Verified(p, 10); });
Run("A3", "File uses LF only, no BOM, final newline", () =>
{
    var p = NewFile("a3"); Fill(Open(p), 3); var b = File.ReadAllBytes(p);
    var ok = b[^1] == '\n' && !b.Contains((byte)'\r') && b[0] == '{';
    return (ok, $"last byte 0x{b[^1]:x2}, CR present={b.Contains((byte)'\r')}, first byte 0x{b[0]:x2}");
});
Run("A4", "Write returns the entry id, so a summary can reference it", () => { var e = Open(NewFile("a4")).Write(LedgerEntryType.Monitor, "w"); return (Guid.TryParse(e.EntryId, out _) && e.Sequence == 0, $"GUID-form id returned, sequence {e.Sequence}"); });
Run("A5", "fsync: true works", () => { var p = NewFile("a5"); Fill(Open(p, fsync: true), 5); return Verified(p, 5); });

// ---- B. Payload value types (7.2 V-6) ----
foreach (var (name, value, allowed) in new (string, object?, bool)[]
{
    ("string", "text", true), ("non-ASCII and emoji", "Te Whanganui-a-Tara \u0101 \U0001F33F", true), ("int", 7, true), ("long", 9007199254740993L, true),
    ("double", 1.1, true), ("double 2.0 stays a double", 2.0, true), ("small double", 1e-7, true), ("bool", true, true), ("null", null, true), ("array", new[] { "a", "b" }, true),
    ("nested object", new Dictionary<string, object?> { ["k"] = 1 }, true), ("decimal", 12.50m, false), ("DateTimeOffset", DateTimeOffset.UnixEpoch, false), ("Guid", Guid.Empty, false),
})
{
    Run("B-" + name, $"Payload value: {name}", () =>
    {
        var p = NewFile("b-" + Guid.NewGuid().ToString("N"));
        var ledger = Open(p);
        var result = Attempt(() => ledger.Write(LedgerEntryType.Monitor, "w", payload: new Dictionary<string, object?> { ["v"] = value }));
        var accepted = result == "no exception";
        return (accepted == allowed && (accepted ? Verified(p, 1).Item1 : new FileInfo(p).Length == 0), accepted ? "accepted, round-trips and verifies" : $"refused with {result}; file unchanged");
    });
}

Run("B-NaN", "Payload value: NaN", () => { var p = NewFile("b-nan"); var l = Open(p); var w = Attempt(() => l.Write(LedgerEntryType.Monitor, "w", payload: new Dictionary<string, object?> { ["v"] = double.NaN })); var r = Attempt(() => l.VerifyIntegrity()); return (w == "no exception" && r != "no exception", $"write: {w}; then verify: {r} (the ledger poisons itself)"); });
Run("B-lone-surrogate", "Payload value: broken Unicode (lone surrogate)", () => { var p = NewFile("b-sur"); var l = Open(p); var w = Attempt(() => l.Write(LedgerEntryType.Monitor, "w", payload: new Dictionary<string, object?> { ["v"] = "\ud800" })); var r = Attempt(() => l.VerifyIntegrity()); return (w == "no exception" && r != "no exception", $"write: {w}; then verify: {r} (the ledger poisons itself)"); });

// ---- C. Concurrency (7.2 V-2) ----
Run("C1", "8 threads share one instance, 400 writes", () => { var p = NewFile("c1"); var l = Open(p); Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ => Fill(l, 50)); return Verified(p, 400); });
Run("C2", "8 threads, each with its own instance, 400 writes", () => { var p = NewFile("c2"); Open(p); Parallel.For(0, 8, new ParallelOptions { MaxDegreeOfParallelism = 8 }, _ => Fill(Open(p), 50)); return Verified(p, 400); });
Run("C3", "4 processes write at once, 400 writes", () =>
{
    var p = NewFile("c3"); Open(p);
    var children = Enumerable.Range(0, 4).Select(i => Child("child-write", p, "100", $"proc{i}")).ToList();
    children.ForEach(c => c.WaitForExit());
    var (ok, seen) = Verified(p, 400);
    return (ok && children.All(c => c.ExitCode == 0), seen);
});
Run("C4", "A reader reads whole lines while another process writes", () =>
{
    var p = NewFile("c4"); Open(p);
    using var child = Child("child-write", p, "300", "w");
    int reads = 0, torn = 0;
    while (!child.HasExited) { reads++; if (Attempt(() => Open(p).VerifyIntegrity()) != "no exception") torn++; }
    child.WaitForExit();
    return (Verified(p, 300).Item1, $"{reads} reads during writing, {torn} saw a partly written last line; final file valid");
});

// ---- D. Locks and time limits (7.3.3 OD-04) ----
Run("D1", "Another process holds the SDK lock: how long does Write block?", () =>
{
    var p = NewFile("d1"); var l = Open(p); Fill(l, 1);
    using var holder = Child("child-hold-sdk-lock", p + ".lock"); holder.StandardOutput.ReadLine();
    var clock = Stopwatch.StartNew(); var result = Attempt(() => Fill(l, 1)); clock.Stop();
    holder.Kill(); holder.WaitForExit();
    var after = Attempt(() => Fill(l, 1));
    return (result != "no exception" && after == "no exception" && clock.Elapsed.TotalSeconds > 25, $"blocked {clock.Elapsed.TotalSeconds:F1} s, then {result}; after the holder was killed: {after}. The SDK offers no setting for this limit");
});
Run("D2", "A writer-owned gate file (FileShare.None) excludes another process and fails fast", () =>
{
    var gate = Path.Combine(root, "writer.gate");
    using var holder = Child("child-hold-gate", gate); holder.StandardOutput.ReadLine();
    var clock = Stopwatch.StartNew();
    var blocked = Attempt(() => { using var g = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); });
    clock.Stop();
    holder.Kill(); holder.WaitForExit();
    var freed = "IOException";
    for (var i = 0; i < 100 && freed != "no exception"; i++) { freed = Attempt(() => { using var g = new FileStream(gate, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }); if (freed != "no exception") Thread.Sleep(20); }
    return (blocked == "IOException" && freed == "no exception", $"while held: {blocked} in {clock.ElapsedMilliseconds} ms; after the holder was killed: {freed}");
});

// ---- E. Interrupted and damaged files (7.2 V-4) ----
Run("E1", "Kill a writer process at random moments, 25 times", () =>
{
    var p = NewFile("e1"); Open(p); var random = new Random(7); int damaged = 0;
    for (var i = 0; i < 25; i++)
    {
        using var child = Child("child-write", p, "1000000", "k"); Thread.Sleep(random.Next(150, 400)); child.Kill(); child.WaitForExit();
        if (!ChainCheck.File(p).Ok) damaged++;
    }
    var check = ChainCheck.File(p);
    return (damaged == 0, $"{damaged} of 25 kills left a damaged file; {check.Entries} entries in the file. This is a process kill, not a power loss");
});
Run("E2", "Last line cut short (a partial write)", () =>
{
    var p = NewFile("e2"); Fill(Open(p), 3); var b = File.ReadAllBytes(p); File.WriteAllBytes(p, b[..^40]); var before = Hash(p);
    var w = Attempt(() => Fill(Open(p), 1)); var ver = Attempt(() => Open(p).VerifyIntegrity());
    return (w != "no exception" && ver != "no exception" && Hash(p) == before, $"Write throws {w}; VerifyIntegrity throws {ver}; file unchanged");
});
Run("E3", "Last line complete but its newline is missing", () =>
{
    var p = NewFile("e3"); Fill(Open(p), 3); var b = File.ReadAllBytes(p); File.WriteAllBytes(p, b[..^1]);
    var w = Attempt(() => Fill(Open(p), 1)); var ver = Attempt(() => Open(p).VerifyIntegrity());
    return (w == "no exception" && ver != "no exception", $"Write: {w}, and two entries are now glued on one line; VerifyIntegrity throws {ver}");
});
Run("E4", "Earlier entry altered, last entry intact", () =>
{
    var p = NewFile("e4"); Fill(Open(p), 5); File.WriteAllText(p, File.ReadAllText(p).Replace("\"n\": 1}", "\"n\": 9}"));
    var ver = Open(p).VerifyIntegrity(); var w = Attempt(() => Fill(Open(p), 1));
    return (!ver && w == "no exception", $"VerifyIntegrity={ver}, but Write: {w} (it extends a broken chain)");
});
Run("E5", "Last entry altered", () => { var p = NewFile("e5"); Fill(Open(p), 3); File.WriteAllText(p, File.ReadAllText(p).Replace("\"n\": 2}", "\"n\": 9}")); var w = Attempt(() => Fill(Open(p), 1)); return (w == "LedgerIntegrityException", $"Write refused with {w}"); });
Run("E6", "Last entries removed (tail truncation)", () => { var p = NewFile("e6"); Fill(Open(p), 5); File.WriteAllLines(p, File.ReadAllLines(p)[..3]); var ver = OperatingSystem.IsWindows() ? NormaliseAndVerify(p) : Open(p).VerifyIntegrity(); return (ver, $"VerifyIntegrity={ver}: not detected from the file alone"); });
Run("E7", "The same write sent twice", () => { var p = NewFile("e7"); var l = Open(p); l.Write(LedgerEntryType.Monitor, "w", decisionId: "same"); l.Write(LedgerEntryType.Monitor, "w", decisionId: "same"); return Verified(p, 2) is (true, _) ? (true, "two entries stored; no duplicate protection") : (false, "unexpected"); });

// ---- F. File states ----
Run("F1", "Open a path that does not exist", () => { var p = NewFile("f1"); var existed = File.Exists(p); var ver = Open(p).VerifyIntegrity(); return (!existed && File.Exists(p) && ver, "an empty ledger is created silently and verifies as valid"); });
Run("F2", "Folder does not exist", () => { var r = Attempt(() => Open(Path.Combine(root, "no-such-folder", "x.jsonl"))); return (r == "DirectoryNotFoundException", r); });
Run("F3", "Ledger file is read-only", () =>
{
    var p = NewFile("f3"); var l = Open(p); Fill(l, 2); File.SetAttributes(p, FileAttributes.ReadOnly); var before = Hash(p);
    var w = Attempt(() => Fill(l, 1)); var ver = Open(p).VerifyIntegrity(); File.SetAttributes(p, FileAttributes.Normal);
    var runningAsRoot = !OperatingSystem.IsWindows() && Environment.UserName == "root";
    return (runningAsRoot || (w == "UnauthorizedAccessException" && ver && Hash(p) == before), runningAsRoot ? $"not meaningful as root: {w}" : $"Write: {w}; still readable; file unchanged");
});
Run("F4", "Another program holds the ledger file with no sharing", () =>
{
    var p = NewFile("f4"); var l = Open(p); Fill(l, 2);
    using var hold = new FileStream(p, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    var w = Attempt(() => Fill(l, 1)); return (w == "IOException", $"Write: {w}");
});
Run("F5", "A clock that moves backwards", () =>
{
    var p = NewFile("f5"); var l = Open(p); var real = VslClock.Provider;
    try { VslClock.Provider = new FixedClock(DateTimeOffset.UnixEpoch.AddYears(56)); Fill(l, 1); VslClock.Provider = new FixedClock(DateTimeOffset.UnixEpoch.AddYears(55)); Fill(l, 1); }
    finally { VslClock.Provider = real; }
    return (Verified(p, 2).Item1, "accepted: ledger timestamps are not ordered, so sequence must be used");
});

// ---- G. Size and speed (7.3.3 OD-03). Observations on this machine only. ----
foreach (var count in new[] { 700, 7_000, 70_000 })
{
    Run($"G-{count}", $"Read and verify a ledger of {count} entries ({count / 7} decisions)", () =>
    {
        var p = NewFile($"g{count}"); BuildLarge(p, count);
        var sdk = Stopwatch.StartNew(); var ok = Open(p).VerifyIntegrity(); sdk.Stop();
        var own = Stopwatch.StartNew(); var check = ChainCheck.File(p); own.Stop();
        var l = Open(p); var append = Stopwatch.StartNew(); Fill(l, 7); append.Stop();
        return (ok && check.Ok, $"{new FileInfo(p).Length / 1024.0 / 1024.0:F1} MB; SDK verify {sdk.ElapsedMilliseconds} ms; separate check {own.ElapsedMilliseconds} ms; 7 appends {append.ElapsedMilliseconds} ms");
    });
}
Run("G-fsync", "100 appends with fsync: true", () => { var p = NewFile("gf"); var l = Open(p, true); var c = Stopwatch.StartNew(); Fill(l, 100); c.Stop(); return (true, $"{c.ElapsedMilliseconds / 100.0:F1} ms each"); });

// ---- H. Cross-language and cross-platform ----
var here = AppContext.BaseDirectory;
var golden = Path.Combine(here, "fixtures", "linux-dotnet10.jsonl.b64");
if (File.Exists(golden)) Run("H1", "A ledger written by .NET 10 on Linux verifies here and can be extended", () => { var p = NewFile("h1"); File.WriteAllBytes(p, Convert.FromBase64String(File.ReadAllText(golden))); var (ok, seen) = Verified(p, 12); Fill(Open(p), 2); return (ok && Verified(p, 14).Item1, seen + "; then extended by 2 and still valid"); });
if (vectors is not null)
{
    var data = (Dictionary<string, object?>)PythonJson.Parse(File.ReadAllText(vectors))!;
    var source = (string)data["generated_from"]!;
    var text = (string)((Dictionary<string, object?>)data["ledger"]!)["jsonl"]!;
    Run("H2", "A ledger written by the vendor's Python vsl-core verifies in .NET", () => { var p = NewFile("h2"); File.WriteAllText(p, text); var count = text.Count(c => c == '\n'); var (ok, seen) = Verified(p, count); return (ok, $"{seen} ({source})"); });
    Run("H3", "Python and .NET write numbers the same way", () => { var list = (List<object?>)data["floats"]!; var bad = list.Cast<Dictionary<string, object?>>().Count(f => PythonJson.FormatFloat(BitConverter.UInt64BitsToDouble(Convert.ToUInt64((string)f["bits"]!, 16))) != (string)f["json"]!); return (bad == 0, $"{list.Count - bad} of {list.Count} vendor float vectors match"); });
}

var dll = typeof(VerbaLedger).Assembly.Location;
var report = new StringBuilder()
    .AppendLine("# VerbaLedger compatibility results").AppendLine()
    .AppendLine($"- Run at: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}")
    .AppendLine($"- Operating system: {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})")
    .AppendLine($"- Runtime: {RuntimeInformation.FrameworkDescription}")
    .AppendLine($"- SuperSemantics.Vsl.dll SHA-256: `{Hash(dll)}`")
    .AppendLine($"- Scenarios: {rows.Count}; different from expected: {unexpected}").AppendLine()
    .AppendLine("\"AS EXPECTED\" means the SDK did what its source code says. It does not always mean the behaviour is safe: see the observed text.").AppendLine()
    .AppendLine("| ID | Question | Observed | Result |").AppendLine("|---|---|---|---|");
foreach (var r in rows) report.AppendLine($"| {r.Id} | {r.Question} | {r.Observed.Replace("|", "/")} | {r.Verdict} |");
Directory.CreateDirectory(Path.GetDirectoryName(output)!);
File.WriteAllText(output, report.ToString());
Console.WriteLine($"\n{rows.Count} scenarios, {unexpected} different from expected.\nReport: {output}\nWork folder: {root}");
return unexpected == 0 ? 0 : 1;

static string Hash(string path) => Convert.ToHexStringLower(SHA256.HashData(File.ReadAllBytes(path)));

bool NormaliseAndVerify(string path) { File.WriteAllText(path, File.ReadAllText(path).Replace("\r\n", "\n")); return Open(path).VerifyIntegrity(); }

// Builds a valid large file quickly: seals in memory with the SDK, then writes the SDK's own line format once.
static void BuildLarge(string path, int count)
{
    var ledger = new VerbaLedger();
    using var writer = new StreamWriter(path, append: false, new UTF8Encoding(false)) { NewLine = "\n" };
    for (var i = 0; i < count; i++)
    {
        var entry = ledger.Write(LedgerEntryType.Monitor, "procurement-governance", decisionId: $"decision-{i / 7}", payload: new Dictionary<string, object?>
        {
            ["governanceDecisionId"] = $"decision-{i / 7}", ["conditionCode"] = "PRE-01", ["conditionOrder"] = i % 7, ["passed"] = true, ["gammaHat"] = 1.25, ["gammaThreshold"] = 1.1,
            ["policyReference"] = "budget-headroom", ["findingCodes"] = "", ["sealedProposalHash"] = new string('a', 64), ["recommendationOnly"] = true, ["procurementApproved"] = false,
        });
        writer.WriteLine(PythonJson.SerializeDefault(entry.ToDictionary()));
    }
}

internal sealed class FixedClock(DateTimeOffset now) : TimeProvider
{
    public override DateTimeOffset GetUtcNow() => now;
}
