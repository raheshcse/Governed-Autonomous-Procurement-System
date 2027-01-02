using System.Diagnostics;
using System.Text;
using AuditLedger.Custodian;
using AuditLedger.Format;
using AuditLedger.Signing;
using AuditLedger.Verifier;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Procurement.Api.GovernanceAudit;
using Procurement.Api.Tests.GovernanceAudit;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Governance.Models;
using Procurement.Governance.Policies;
using Procurement.Incidents;
using Procurement.Infrastructure.GovernanceAudit;

namespace Procurement.AuditTrail.Tests;

/// <summary>
/// A throw-away folder with everything the audit trail needs: the real register database, a real ledger written by the real SDK, separate folders for custody, checkpoints,
/// keys and reports. Nothing here touches the repository's data folder or the sample ledger.
/// </summary>
internal sealed class TrailWorld : IAsyncDisposable
{
    public const string LedgerId = "test-ledger-1";
    public const string WriterLabel = "governance-audit-writer";
    public const string CustodianLabel = "test-custodian";

    private readonly List<GovernanceAuditLedgerWriter> _writers = [];

    public TrailWorld(bool initialise = true)
    {
        Folder = Path.Combine(Path.GetTempPath(), "audit-trail-" + Guid.NewGuid().ToString("N"));
        foreach (var f in new[] { "ledger", "custody", "checkpoints", "keys", "reports", "incidents", "db" })
        {
            Directory.CreateDirectory(Path.Combine(Folder, f));
        }

        using (var db = Contexts().CreateDbContext())
        {
            db.Database.Migrate();
        }

        Custody = new LedgerCustody(Path.Combine(Folder, "custody"));
        if (initialise)
        {
            Custody.Initialise(LedgerId, LedgerPath, DateTimeOffset.UtcNow);
        }
    }

    public string Folder { get; }

    public LedgerCustody Custody { get; }

    public string LedgerPath => Path.Combine(Folder, "ledger", "audit.jsonl");

    public string DatabasePath => Path.Combine(Folder, "db", "audit.db");

    public string CheckpointsPath => Path.Combine(Folder, "checkpoints", "checkpoints.jsonl");

    public string AttestationsPath => Path.Combine(Folder, "checkpoints", "attestations.jsonl");

    public string AnchorsPath => Path.Combine(Folder, "checkpoints", "attestation-checkpoints.jsonl");

    public string RegistryPath => Path.Combine(Folder, "keys", "registry.jsonl");

    public string ReportsFolder => Path.Combine(Folder, "reports");

    public string ExportPath => Path.Combine(Folder, "db", "register-export.json");

    public string IncidentsPath => Path.Combine(Folder, "incidents", "incidents.jsonl");

    /// <summary>
    /// The ledger as it is now, also while a writer has it open, as the program itself reads it (<see cref="LedgerScan"/>). File.ReadAllBytes would not allow other writers, and
    /// Windows then refuses it with "being used by another process".
    /// </summary>
    public byte[] LedgerBytes
    {
        get
        {
            using var stream = new FileStream(LedgerPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var copy = new MemoryStream();
            stream.CopyTo(copy);
            return copy.ToArray();
        }
    }

    public LedgerScan Scan() => LedgerScan.Read(LedgerBytes);

    private sealed class Factory(string connection) : IDbContextFactory<GovernanceAuditDbContext>
    {
        public GovernanceAuditDbContext CreateDbContext() => new(new DbContextOptionsBuilder<GovernanceAuditDbContext>().UseSqlite(connection).Options);
    }

    public IDbContextFactory<GovernanceAuditDbContext> Contexts() => new Factory($"Data Source={DatabasePath};Pooling=False;Default Timeout=1");

    public DbGovernanceDecisionRegister Register() => new(Contexts());

    public AuditLedgerOptions Options(Action<AuditLedgerOptions>? change = null)
    {
        // Limits are generous so a slow machine does not turn a logic test into a timing test. Tests about limits set their own.
        var o = new AuditLedgerOptions { Enabled = true, LedgerPath = LedgerPath, CustodyFolder = Path.Combine(Folder, "custody"), AttemptLimit = TimeSpan.FromSeconds(30), GateLimit = TimeSpan.FromSeconds(10), IdentityLabel = WriterLabel };
        change?.Invoke(o);
        return o;
    }

    public GovernanceAuditLedgerWriter Writer(ILedgerAppender? appender = null, Action<AuditLedgerOptions>? change = null)
    {
        var w = appender is null ? new GovernanceAuditLedgerWriter(Options(change), Register()) : new GovernanceAuditLedgerWriter(Options(change), Register(), appender);
        _writers.Add(w);
        return w;
    }

    public GovernanceAuditRecorder Recorder(IAuditLedgerWriter? writer, IAuditProblemSink? sink = null, TimeSpan? total = null) =>
        new(Register(), new GovernanceAuditOptions { TotalLimit = total ?? TimeSpan.FromSeconds(10), RegisterLimit = TimeSpan.FromSeconds(8) }, new GovernancePolicyOptions(), writer, problems: sink);

    /// <summary>One real governance evaluation, recorded through the real recorder.</summary>
    public async Task<(GovernanceAuditStatus Status, string Id)> DecideAsync(IAuditLedgerWriter? writer, FakeEvidence? evidence = null, IAuditProblemSink? sink = null, TimeSpan? total = null)
    {
        var decision = await Decisions.EvaluateAsync(evidence);
        var id = Guid.NewGuid().ToString("D");
        return (await Recorder(writer, sink, total).RecordAsync(new GovernanceAuditInput(id, decision.RunId, decision)), id);
    }

    public async Task<IReadOnlyList<string>> DecideManyAsync(int count)
    {
        var writer = Writer();
        var ids = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var (status, id) = await DecideAsync(writer);
            Assert.Equal(LedgerPersistenceStatus.Persisted, status.Persistence);
            ids.Add(id);
        }

        return ids;
    }

    public async Task<LedgerPersistenceStatus> StoredStatusAsync(string id) => (await Register().FindAsync(id, CancellationToken.None))!.LatestPersistenceStatus;

    public async Task ExportAsync(DateTimeOffset? now = null) =>
        File.WriteAllText(ExportPath, (await AuditOperations.ExportAsync(Register(), now ?? DateTimeOffset.UtcNow)).ToJson());

    // ---------- keys ----------

    public const string Passphrase = "correct horse battery staple";

    /// <summary>Keys are slow to make on purpose (key stretching), so each test run makes a few and shares them. They are only ever in the temp folder.</summary>
    private static readonly Lazy<Dictionary<string, string>> SharedKeys = new(() =>
    {
        var folder = Path.Combine(Path.GetTempPath(), "audit-trail-keys-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => Directory.Delete(folder, true);
        return new[] { "root", "other-root", "checkpoint", "checkpoint2", "writer", "writer2", "alice", "bob", "stranger" }.ToDictionary(n => n, n =>
        {
            var path = Path.Combine(folder, n + ".key");
            EvidenceSigner.Create(path, Passphrase).Dispose();
            return path;
        });
    });

    public static string KeyFile(string name) => SharedKeys.Value[name];

    private readonly Dictionary<string, EvidenceSigner> _signers = [];

    public EvidenceSigner Key(string name) => _signers.TryGetValue(name, out var s) ? s : _signers[name] = EvidenceSigner.Load(KeyFile(name), Passphrase);

    public CustodianService Custodian { get; } = new();

    public RegisteredKey Describe(string key, string purpose, string label, string? ledgerId = null, DateTimeOffset? from = null, DateTimeOffset? to = null) =>
        new(Key(key).KeyId, purpose, Key(key).PublicKey, "test-role", label, ledgerId ?? (purpose == KeyPurpose.IncidentReview ? "*" : LedgerId), from ?? DateTimeOffset.UtcNow.AddDays(-1), to ?? DateTimeOffset.UtcNow.AddDays(30), KeyState.Active, null, null, null);

    /// <summary>A registry with one checkpoint key, one writer-attestation key and two human reviewers.</summary>
    public KeyRegistry SetUpKeys() => Custodian.ChangeRegistry(RegistryPath, Key("root"), _ =>
    [
        Describe("checkpoint", KeyPurpose.Checkpoint, CustodianLabel), Describe("writer", KeyPurpose.WriterAttestation, WriterLabel),
        Describe("alice", KeyPurpose.IncidentReview, "alice.example"), Describe("bob", KeyPurpose.IncidentReview, "bob.example"),
    ]);

    public KeyRegistry Registry() => KeyRegistry.Load(RegistryPath, Key("root").KeyId);

    public KeyRegistry ChangeKey(string name, KeyState state, DateTimeOffset since, DateTimeOffset? window = null) => Custodian.ChangeRegistry(RegistryPath, Key("root"),
        keys => keys.Select(k => k.KeyId == Key(name).KeyId ? k with { State = state, StateSince = since, CompromiseWindowStart = window, Reason = "TEST" } : k));

    public async Task WitnessAsync(bool signed = true)
    {
        Custodian.Checkpoint(LedgerId, LedgerPath, CheckpointsPath, CustodianLabel, signed ? Key("checkpoint") : null, signed ? Registry() : null);
        if (signed)
        {
            await ExportAsync();
            Custodian.Attest(LedgerId, LedgerPath, AttestationsPath, RegisterExport.Parse(File.ReadAllBytes(ExportPath)), WriterLabel, Key("writer"), Registry());
            Custodian.CheckpointAttestations(LedgerId, AttestationsPath, AnchorsPath, CustodianLabel, Key("checkpoint"), Registry());
        }
    }

    // ---------- verifying ----------

    public VerificationRequest Request(VerificationProfile profile, bool authenticity = false) => new(LedgerId, LedgerPath, profile)
    {
        CheckpointsPath = CheckpointsPath, RegisterExportPath = ExportPath, Authenticity = authenticity, AttestationsPath = AttestationsPath, AttestationCheckpointsPath = AnchorsPath,
        RegistryPath = RegistryPath, PinnedRootKeyId = authenticity ? Key("root").KeyId : null, ReportsFolder = ReportsFolder, WriteGrace = TimeSpan.Zero, RereadDelay = TimeSpan.FromMilliseconds(50),
    };

    /// <summary>Runs the verifier and stores the report, as the real program does.</summary>
    public VerificationReport Verify(VerificationProfile profile, bool authenticity = false, Func<VerificationRequest, VerificationRequest>? change = null, bool save = true)
    {
        var request = Request(profile, authenticity);
        var report = new VerificationRun(change?.Invoke(request) ?? request).Execute();
        if (save)
        {
            ReportStore.Save(ReportsFolder, report);
        }

        return report;
    }

    public byte[] LatestReport => File.ReadAllBytes(ReportStore.LatestPath(ReportsFolder));

    // ---------- incidents ----------

    public IncidentLog Incidents() => new(IncidentsPath, Registry);

    public Incident Decide(IncidentLog log, string incidentId, string action, string who, string? digest = null, string? successor = null, string? key = null, DateTimeOffset? at = null)
    {
        var i = log.Find(incidentId)!;
        var body = new IncidentReviewRecord(i.LedgerId, incidentId, action, digest ?? i.EvidenceDigest, who + ".example", "TEST_REASON", successor, at ?? DateTimeOffset.UtcNow).ToBody();
        return log.Review(Key(key ?? who).Sign(EvidenceContext.IncidentReview, body));
    }

    // ---------- damage ----------

    public string[] Lines() => Encoding.UTF8.GetString(LedgerBytes).TrimEnd('\n').Split('\n');

    public void WriteLines(IEnumerable<string> lines) => File.WriteAllText(LedgerPath, string.Concat(lines.Select(l => l + "\n")));

    /// <summary>The strongest attack without a key: change one record and calculate every later hash again, so the chain itself is perfect.</summary>
    public void RewriteWholeChain(int fromSequence, Action<Dictionary<string, object?>> change)
    {
        var previous = Hashing.Genesis;
        var output = new List<string>();
        foreach (var (line, i) in Lines().Select((l, i) => (l, i)))
        {
            var map = StrictJson.ParseObject(Encoding.UTF8.GetBytes(line));
            if (i == fromSequence)
            {
                change((Dictionary<string, object?>)map["payload"]!);
            }

            map["prev_hash"] = previous;
            map.Remove("entry_hash");
            previous = CanonicalJson.Hash(map);
            map["entry_hash"] = previous;
            output.Add(CanonicalJson.Text(map));
        }

        WriteLines(output);
    }

    // ---------- real processes ----------

    /// <summary>
    /// Kills a running process as soon as the ledger has reached a size. The watching has its own thread and no await: on a busy machine a continuation can be minutes away
    /// from "now", and by then the process has finished by itself and nothing was tested. True when the process was still running and was killed.
    /// </summary>
    public Task<bool> KillWhenLedgerReachesAsync(Process process, long bytes, TimeSpan limit)
    {
        var answer = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        new Thread(() =>
        {
            try
            {
                var clock = Stopwatch.StartNew();
                while (!process.HasExited && new FileInfo(LedgerPath).Length < bytes && clock.Elapsed < limit)
                {
                    Thread.Sleep(1);
                }

                var running = !process.HasExited;
                if (running)
                {
                    process.Kill(); // SIGKILL or TerminateProcess: no clean-up code runs
                }

                answer.SetResult(running);
            }
            catch (Exception ex)
            {
                answer.SetException(ex);
            }
        }) { IsBackground = true, Priority = ThreadPriority.AboveNormal }.Start();
        return answer.Task;
    }

    /// <summary>
    /// Waits until no program has the ledger open for writing. Needed after a kill: Windows enforces file sharing, and it can report the end of a process (or a virus scanner can
    /// still be looking at the file) a moment before the file is free. A writer that stays is a failure. Returns how long it took.
    /// </summary>
    public async Task<TimeSpan> WaitUntilNoWriterAsync()
    {
        var clock = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var free = new FileStream(LedgerPath, FileMode.Open, FileAccess.Read, FileShare.Read); // fails while anybody can still write
                return clock.Elapsed;
            }
            catch (IOException ex) when (ex is not FileNotFoundException)
            {
                Assert.True(clock.Elapsed < TimeSpan.FromSeconds(30), "The ledger was still held open 30 seconds after the writing process ended: " + ex.Message);
                await Task.Delay(20);
            }
        }
    }

    public static string Tool(string project) =>
        Path.Combine(AppContext.BaseDirectory.Replace(Path.Combine("tests", "Procurement.AuditTrail.Tests"), Path.Combine("src", project)), project + ".dll");

    public static Process Start(string project, IReadOnlyDictionary<string, string>? environment, params string[] arguments)
    {
        var info = new ProcessStartInfo(Environment.ProcessPath is { } p && Path.GetFileNameWithoutExtension(p) == "dotnet" ? p : "dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        info.ArgumentList.Add(Tool(project));
        foreach (var a in arguments)
        {
            info.ArgumentList.Add(a);
        }

        foreach (var (k, v) in environment ?? new Dictionary<string, string>())
        {
            info.Environment[k] = v;
        }

        return Process.Start(info)!;
    }

    public static async Task<(int Exit, string Output)> RunAsync(string project, IReadOnlyDictionary<string, string>? environment, params string[] arguments)
    {
        using var process = Start(project, environment, arguments);
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(120));
        return (process.ExitCode, await output + await error);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var w in _writers)
        {
            await w.DisposeAsync();
        }

        foreach (var s in _signers.Values)
        {
            s.Dispose();
        }

        SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(Folder, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // A leftover temp folder is harmless.
        }
    }
}
