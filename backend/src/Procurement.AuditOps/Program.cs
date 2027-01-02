using System.Security.Cryptography;
using AuditLedger.Format;
using AuditLedger.Signing;
using Microsoft.EntityFrameworkCore;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;
using Procurement.Core.Audit;
using Procurement.Incidents;
using Procurement.Infrastructure.GovernanceAudit;

const string usage = """
    Procurement.AuditOps: operator commands for the audit trail. Development use only. A person runs it; the API and the agent cannot.
      init-ledger          --custody FOLDER --ledger FILE --ledger-id ID
      status               --custody FOLDER [--audit-db FILE]    (with the database: how many decisions are not in the ledger)
      export-register      --audit-db FILE --out FILE
      complete-late        --audit-db FILE --custody FOLDER --ledger FILE [--verifier-report FILE] [--retry-conflicts yes]
      confirm-checkpoints  --audit-db FILE --ledger-id ID --ledger FILE --checkpoints FILE --reports FOLDER
      incidents            --log FILE [--registry FILE --root KEYID --min-registry-version N]
      import-report        --log FILE --reports FOLDER
      set-aside-torn-line  --log FILE [--evidence-store FILE]    (after a crash: keeps a half-written last line in its own file. Only checkpoint and attestation files)
      quarantine           --custody FOLDER --reason CODE        (stops writing by hand)
      link-quarantine      --custody FOLDER --log FILE --incident ID
      decide               --log FILE --registry FILE --root KEYID --min-registry-version N --incident ID --action ACKNOWLEDGE|AUTHORISE_RECOVERY|REJECT_RECOVERY|CLOSE --reason CODE
                           --reviewer NAME --evidence-digest DIGEST --key FILE --passphrase-env NAME [--successor-ledger-id ID]
      record-verification  --log FILE --registry FILE --root KEYID --min-registry-version N --incident ID --custody FOLDER --reports FOLDER | --evidence FILE
      lift-quarantine      --custody FOLDER --log FILE --registry FILE --root KEYID --min-registry-version N --incident ID
      start-successor      --custody FOLDER --log FILE --registry FILE --root KEYID --min-registry-version N --incident ID --ledger-id NEWID --ledger NEWFILE
      backup               --out NEWFOLDER [--procurement-db FILE] [--audit-db FILE] [--identity-db FILE] [--custody FOLDER] [--checkpoints-folder FOLDER] [--registry FILE] [--reports FOLDER] [--log FILE]
                           [--order-ledger FILE --order-checkpoint FILE] [--order-keys FOLDER]
                           (--order-keys copies the public keys only. --custody also copies the ledger. Private keys are never copied. Note the manifest fingerprint somewhere else)
      verify-backup        --backup FOLDER [--manifest-sha256 HASH]
      restore              --backup FOLDER --to NEWFOLDER | --to-original yes --manifest-sha256 HASH [--keep-existing yes] [--custody FOLDER|none]
                           (never overwrites. A ledger that goes back to its place is under quarantine until two people decide.
                           --custody is only for a backup without custody files: where the ledger in use has them, or "none")
    --min-registry-version is the newest key-list version you know of (the custodian prints it). An older list may hide a withdrawn key and is refused.
    """;
var o = new Dictionary<string, string>(StringComparer.Ordinal);
string Need(string name) => o.GetValueOrDefault(name) ?? throw new ArgumentException("Missing " + name);
IncidentLog Log() => new(Need("--log"), o.ContainsKey("--registry") ? () => KeyRegistry.Load(Need("--registry"), Need("--root"), int.Parse(Need("--min-registry-version"), System.Globalization.CultureInfo.InvariantCulture), TimeSpan.FromDays(90)) : null);
DbGovernanceDecisionRegister Register() => File.Exists(Need("--audit-db"))
    ? new DbGovernanceDecisionRegister(new Contexts(GovernanceAuditDatabaseLocation.Resolve($"Data Source={Need("--audit-db")};Pooling=False", null)))
    : throw new ArgumentException("The audit database does not exist.");
var operations = new AuditOperations();

// The usage text is the one list of commands and their options: a command's own line and the indented lines after it.
HashSet<string> OptionsOf(string command)
{
    var found = new HashSet<string>(StringComparer.Ordinal);
    var inside = false;
    foreach (var line in usage.Split('\n'))
    {
        var name = System.Text.RegularExpressions.Regex.Match(line, "^ {2}([a-z][a-z-]*) ").Groups[1].Value;
        inside = name.Length > 0 ? name == command : inside && line.StartsWith("   ", StringComparison.Ordinal);
        if (inside)
        {
            found.UnionWith(System.Text.RegularExpressions.Regex.Matches(line, "--[a-z][a-z0-9-]*").Select(m => m.Value));
        }
    }

    return found;
}

try
{
    if (args.Length == 0 || args.Length % 2 == 0)
    {
        Console.Error.WriteLine(usage);
        return 2;
    }

    for (var i = 1; i < args.Length; i += 2)
    {
        // A mistyped or repeated name, or one that this command does not know, must never silently mean something else.
        if (!OptionsOf(args[0]).Contains(args[i]) || !o.TryAdd(args[i], args[i + 1]))
        {
            throw new ArgumentException($"Unknown or repeated option: {args[i]}");
        }
    }

    switch (args[0])
    {
        case "init-ledger":
            var made = new LedgerCustody(Need("--custody")).Initialise(Need("--ledger-id"), Need("--ledger"), DateTimeOffset.UtcNow);
            Console.WriteLine($"Ledger {made.LedgerId} is set up and empty. It is a NON-EVIDENTIAL development ledger.");
            return 0;
        case "status":
            var custody = new LedgerCustody(Need("--custody"));
            Console.WriteLine($"Ledger: {custody.Identity()?.LedgerId ?? "(not set up)"} at {custody.Identity()?.LedgerPath}");
            Console.WriteLine($"Predecessor: {custody.Identity()?.PredecessorLedgerId ?? "(none)"} {custody.Identity()?.PredecessorSha256}");
            Console.WriteLine(custody.Quarantine() is { } q ? $"QUARANTINED since {q.Since:u}: {q.ReasonCode} {q.DetailCode} damaged={q.LedgerDamaged}" : "Not quarantined.");
            var end = custody.Tip()?.Sequence;
            Console.WriteLine($"Last known tip: {end?.ToString() ?? "(none)"}");
            if (end >= AuditOperations.PlanSuccessorAtEntries)
            {
                Console.WriteLine("WARNING: this ledger is close to the size the writer can read (256 MiB). When it is reached, writing stops. The Project Owner must decide what comes next.");
            }

            if (o.ContainsKey("--audit-db"))
            {
                var all = await Register().ListAsync(CancellationToken.None);
                Console.WriteLine($"Register: {all.Count} decision(s). Not in the ledger: {all.Count(r => r.LatestPersistenceStatus != LedgerPersistenceStatus.Persisted)}.");
                foreach (var g in all.Where(r => r.LatestPersistenceStatus != LedgerPersistenceStatus.Persisted).GroupBy(r => $"{r.LatestPersistenceStatus} {r.LastReasonCode}").OrderBy(g => g.Key, StringComparer.Ordinal))
                {
                    Console.WriteLine($"  {g.Key}: {g.Count()}, oldest {g.Min(r => r.RecordedAt):u}");
                }
            }

            return 0;
        case "export-register":
            var export = await AuditOperations.ExportAsync(Register(), DateTimeOffset.UtcNow);
            DurableFile.Replace(Path.GetFullPath(Need("--out")), System.Text.Encoding.ASCII.GetBytes(export.ToJson()));
            Console.WriteLine($"{export.Decisions.Count} decision(s) exported.");
            return 0;
        case "complete-late":
            var register = Register();
            var options = new AuditLedgerOptions { Enabled = true, LedgerPath = Need("--ledger"), CustodyFolder = Need("--custody"), VerifierReportPath = o.GetValueOrDefault("--verifier-report", string.Empty), AttemptLimit = TimeSpan.FromSeconds(60), GateLimit = TimeSpan.FromSeconds(10) };
            await using (var writer = new GovernanceAuditLedgerWriter(options, register))
            {
                var late = await operations.CompleteLateAsync(register, register, writer, TimeSpan.FromMinutes(1), o.GetValueOrDefault("--retry-conflicts") == "yes");
                Console.WriteLine($"Attempted {late.Attempted}, persisted {late.Persisted}.");
                foreach (var (id, status, reason) in late.Results.Where(r => r.Status != "Persisted"))
                {
                    Console.WriteLine($"  {id}: {status} {reason}");
                }

                return late.Attempted == late.Persisted ? 0 : 32;
            }

        case "confirm-checkpoints":
            Console.WriteLine($"{await AuditOperations.ConfirmCheckpointsAsync(Register(), Need("--ledger-id"), Need("--ledger"), Need("--checkpoints"), Need("--reports"))} decision(s) confirmed.");
            return 0;
        case "incidents":
            var view = Log().Read();
            foreach (var i in view.Incidents)
            {
                Console.WriteLine($"{i.IncidentId} {i.State} {i.Policy.Severity} {i.Policy.Class} {i.Code} ({i.Component}, ledger {i.LedgerId}) seen {i.Occurrences}x, last {i.LastSeenAt:u}, approvals {i.Approvals.Count}/{i.Policy.ApprovalsNeeded}");
                Console.WriteLine($"   evidence digest to sign: {i.EvidenceDigest}");
            }

            foreach (var p in view.Problems)
            {
                Console.WriteLine("PROBLEM " + p);
            }

            Console.WriteLine($"{view.Incidents.Count(i => i.IsOpen)} open, {view.Incidents.Count(i => !i.IsOpen)} closed.{(o.ContainsKey("--registry") ? string.Empty : " No key registry was given, so no human decision is counted in this view.")}");
            return view.Problems.Count == 0 ? 0 : 33;
        case "import-report":
            var ids = AuditOperations.ImportReport(Log(), Need("--reports"));
            Console.WriteLine(ids.Count == 0 ? "The report has no errors. No incident was opened." : "Incidents: " + string.Join(", ", ids));
            return 0;
        case "set-aside-torn-line":
            Console.WriteLine($"The piece is kept beside the file. Incident: {operations.SetAsideTornLine(Log(), o.GetValueOrDefault("--evidence-store"))}");
            return 0;
        case "quarantine":
            new LedgerCustody(Need("--custody")).QuarantineByHand(Need("--reason"), DateTimeOffset.UtcNow);
            Console.WriteLine("Writing is stopped. Only an incident that two people authorise can lift this.");
            return 0;
        case "link-quarantine":
            AuditOperations.LinkQuarantine(new LedgerCustody(Need("--custody")), Log(), Need("--incident"));
            Console.WriteLine("The incident now names the present quarantine. Approvals given before must be given again.");
            return 0;
        case "decide":
            var log = Log();
            var target = log.Find(Need("--incident")) ?? throw new IncidentRefusedException("INC_NOT_FOUND");
            using (var signer = EvidenceSigner.Load(Need("--key"), Environment.GetEnvironmentVariable(Need("--passphrase-env")) ?? throw new ArgumentException("The passphrase environment variable is not set.")))
            {
                // The digest is typed by the person, from what they reviewed. It is never filled in for them.
                var decision = new IncidentReviewRecord(target.LedgerId, target.IncidentId, Need("--action"), Need("--evidence-digest"), Need("--reviewer"), Need("--reason"), o.GetValueOrDefault("--successor-ledger-id"), DateTimeOffset.UtcNow);
                var after = log.Review(signer.Sign(EvidenceContext.IncidentReview, decision.ToBody()));
                Console.WriteLine($"{after.IncidentId} is now {after.State}. Approvals {after.Approvals.Count}/{after.Policy.ApprovalsNeeded}. This decision is about the audit trail only. It approves no purchase.");
            }

            return 0;
        case "record-verification":
            Console.WriteLine($"{Need("--incident")} is now {(o.TryGetValue("--evidence", out var file) ? Log().RecordOtherEvidence(Need("--incident"), DurableFile.ReadShared(file)) : AuditOperations.RecordVerification(new LedgerCustody(Need("--custody")), Log(), Need("--incident"), Need("--reports"))).State}.");
            return 0;
        case "lift-quarantine":
            operations.LiftQuarantine(new LedgerCustody(Need("--custody")), Log(), Need("--incident"));
            Console.WriteLine("Quarantine lifted.");
            return 0;
        case "start-successor":
            var next = operations.StartSuccessor(new LedgerCustody(Need("--custody")), Log(), Need("--incident"), Need("--ledger-id"), Need("--ledger"));
            Console.WriteLine($"Successor ledger {next.LedgerId} is set up. The old ledger file was not changed.");
            return 0;
        case "backup":
            string[] parts = ["--procurement-db", "--audit-db", "--identity-db", "--custody", "--checkpoints-folder", "--registry", "--reports", "--log", "--order-ledger", "--order-checkpoint", "--order-keys"];
            if (o.Keys.FirstOrDefault(k => k != "--out" && !parts.Contains(k)) is not null || !parts.Any(o.ContainsKey))
            {
                throw new ArgumentException("Unknown option, or nothing to copy was named. A mistyped name must not become a backup with a part missing.");
            }

            var copy = AuditBackup.Create(new BackupSource
            {
                ProcurementDatabase = o.GetValueOrDefault("--procurement-db"), AuditDatabase = o.GetValueOrDefault("--audit-db"), IdentityDatabase = o.GetValueOrDefault("--identity-db"), CustodyFolder = o.GetValueOrDefault("--custody"), CheckpointsFolder = o.GetValueOrDefault("--checkpoints-folder"),
                RegistryFile = o.GetValueOrDefault("--registry"), ReportsFolder = o.GetValueOrDefault("--reports"), IncidentsFile = o.GetValueOrDefault("--log"),
                OrderLedgerFile = o.GetValueOrDefault("--order-ledger"), OrderCheckpointFile = o.GetValueOrDefault("--order-checkpoint"), OrderKeyFolder = o.GetValueOrDefault("--order-keys"),
            }, Need("--out"), DateTimeOffset.UtcNow);
            if (copy.Items.Any(i => i.Name == "databases/governance-audit.db") && !o.ContainsKey("--custody"))
            {
                Console.WriteLine("NOTE: the register was copied without a ledger. If a ledger is in use, make the backup again with --custody.");
            }

            Console.WriteLine($"{copy.Items.Count} file(s), {copy.Items.Sum(i => i.SizeBytes)} bytes. It is not encrypted.");
            Console.WriteLine($"Manifest SHA-256: {copy.Digest()}   Note it somewhere else.");
            if (o.ContainsKey("--custody") && !copy.LedgerSound)
            {
                Console.WriteLine("WARNING: the ledger or its custody files are damaged, cut or missing. The copy is good as evidence only.");
                return 34;
            }

            if (AuditBackup.OrderLedgerChainIsWhole(Need("--out"), copy) is false)
            {
                Console.WriteLine("WARNING: the order evidence ledger is damaged. The copy is good as evidence only.");
                return 34;
            }

            if (o.ContainsKey("--procurement-db") && !o.ContainsKey("--order-ledger"))
            {
                Console.WriteLine("NOTE: the orders were copied without their evidence ledger. If there are orders, make the backup again with --order-ledger and --order-checkpoint.");
            }

            return 0;
        case "verify-backup":
            var seen = AuditBackup.Verify(Need("--backup"), o.GetValueOrDefault("--manifest-sha256"));
            Console.WriteLine($"The backup of {seen.CreatedAt:u} is complete and unchanged: {seen.Items.Count} file(s).{(o.ContainsKey("--manifest-sha256") ? string.Empty : " The manifest itself was not compared with a noted fingerprint.")}");
            return 0;
        case "restore":
            if (o.ContainsKey("--to") == (o.GetValueOrDefault("--to-original") == "yes"))
            {
                throw new ArgumentException("Use --to NEWFOLDER or --to-original yes.");
            }

            var back = AuditBackup.Restore(Need("--backup"), o.GetValueOrDefault("--to"), o.GetValueOrDefault("--manifest-sha256"), o.GetValueOrDefault("--keep-existing") == "yes", DateTimeOffset.UtcNow, o.GetValueOrDefault("--custody"));
            foreach (var path in back.Restored)
            {
                Console.WriteLine("  " + path);
            }

            if (back.Restored.Any(p => Path.GetFileName(p).EndsWith("identity.db", StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine("NOTE: the accounts are as they were at the backup. Someone disabled since then is active again, and old passwords and sessions count again. Run Procurement.IdentityAdmin list and end-sessions --all yes before the API starts.");
            }

            if (back.Restored.Any(p => Path.GetFileName(p).EndsWith("procurement.db", StringComparison.OrdinalIgnoreCase)))
            {
                Console.WriteLine("NOTE: orders, approvals and budget commitments are as they were at the backup. Restore the order ledger and its checkpoint from the same backup, and look at the Auditor's Ledger events page before people go on.");
            }

            Console.WriteLine($"{back.Restored.Count} file(s) restored.{(back.Quarantined ? " The ledger is under quarantine. Run the verifier, then let two people decide." : string.Empty)}");
            return 0;
        default:
            Console.Error.WriteLine(usage);
            return 2;
    }
}
catch (Exception ex) when (ex is ArgumentException or FormatException or OverflowException)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (Exception ex) when (ex is OperationRefusedException or IncidentRefusedException or CustodyException or StrictFormatException)
{
    Console.Error.WriteLine("Refused: " + ex.Message);
    return 30;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or TimeoutException or DbUpdateException or Microsoft.Data.Sqlite.SqliteException)
{
    Console.Error.WriteLine($"Failed ({ex.GetType().Name}).");
    return 31;
}

internal sealed class Contexts(string connectionString) : IDbContextFactory<GovernanceAuditDbContext>
{
    public GovernanceAuditDbContext CreateDbContext() => new(new DbContextOptionsBuilder<GovernanceAuditDbContext>().UseSqlite(connectionString).Options);
}
