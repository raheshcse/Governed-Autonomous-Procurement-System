using System.Globalization;
using AuditLedger.Format;
using AuditLedger.Verifier;

// Exit codes: 0 VALID, 10 INVALID, 11 CHECKPOINT_MISMATCH, 12 INCOMPLETE, 13 UNAVAILABLE, 14 UNVERIFIABLE, 20 the report could not be stored, 2 wrong use, 70 unexpected failure.
// Only 0 means VALID. A crash, a kill or a typing mistake can never look like a good result.
const string usage = """
    AuditLedger.Verifier: checks an audit ledger. It only reads.
      --ledger-id ID --ledger FILE --profile LOCAL|CHECKPOINTED|FULL --reports FOLDER
      [--checkpoints FILE] [--register-export FILE] [--predecessor FILE --predecessor-sha256 HASH]
      [--authenticity --registry FILE --root KEYID --attestations FILE [--attestation-checkpoints FILE]]
      [--grace-seconds N] [--reread-ms N]

    AuditLedger.Verifier orders: checks the order evidence ledger against its signed checkpoint. It only reads, and it needs no secret.
      --ledger FILE --checkpoint FILE --public-key FILE --key KEYID [--known-tip SEQUENCE:HASH]
    """;
try
{
    if (args is ["orders", ..])
    {
        return CheckOrders(args[1..]);
    }

    var o = new Dictionary<string, string>(StringComparer.Ordinal);
    var known = new HashSet<string> { "--ledger-id", "--ledger", "--profile", "--reports", "--checkpoints", "--register-export", "--registry", "--root", "--attestations", "--attestation-checkpoints", "--predecessor", "--predecessor-sha256", "--grace-seconds", "--reread-ms" };
    for (var i = 0; i < args.Length; i++)
    {
        if (args[i] == "--authenticity")
        {
            o[args[i]] = "true";
        }
        else if (known.Contains(args[i]) && i + 1 < args.Length && o.TryAdd(args[i], args[i + 1]))
        {
            i++;
        }
        else
        {
            Console.Error.WriteLine(usage);
            return 2;
        }
    }

    string[] needed = ["--ledger-id", "--ledger", "--profile", "--reports"];
    if (needed.Any(n => !o.ContainsKey(n)) || !Enum.TryParse<VerificationProfile>(o["--profile"], ignoreCase: true, out var profile) || !Enum.IsDefined(profile) || int.TryParse(o["--profile"], out _))
    {
        Console.Error.WriteLine(usage);
        return 2;
    }

    var request = new VerificationRequest(o["--ledger-id"], Path.GetFullPath(o["--ledger"]), profile)
    {
        CheckpointsPath = o.GetValueOrDefault("--checkpoints"),
        RegisterExportPath = o.GetValueOrDefault("--register-export"),
        PredecessorPath = o.GetValueOrDefault("--predecessor"),
        PredecessorSha256 = o.GetValueOrDefault("--predecessor-sha256"),
        Authenticity = o.ContainsKey("--authenticity"),
        RegistryPath = o.GetValueOrDefault("--registry"),
        PinnedRootKeyId = o.GetValueOrDefault("--root"),
        AttestationsPath = o.GetValueOrDefault("--attestations"),
        AttestationCheckpointsPath = o.GetValueOrDefault("--attestation-checkpoints"),
        ReportsFolder = Path.GetFullPath(o["--reports"]),
        WriteGrace = TimeSpan.FromSeconds(int.Parse(o.GetValueOrDefault("--grace-seconds", "30"), CultureInfo.InvariantCulture)),
        RereadDelay = TimeSpan.FromMilliseconds(int.Parse(o.GetValueOrDefault("--reread-ms", "3000"), CultureInfo.InvariantCulture)),
    };
    if (request.WriteGrace < TimeSpan.Zero || request.WriteGrace > VerificationRequest.MaxWriteGrace)
    {
        Console.Error.WriteLine($"--grace-seconds must be from 0 to {(int)VerificationRequest.MaxWriteGrace.TotalSeconds}.");
        return 2;
    }

    if (DurableFile.LiesIn(request.LedgerPath, request.ReportsFolder!))
    {
        Console.Error.WriteLine("The report folder must not be the ledger's folder.");
        return 2;
    }

    var report = new VerificationRun(request).Execute();
    string saved;
    try
    {
        saved = ReportStore.Save(request.ReportsFolder!, report);
    }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
    {
        Console.Error.WriteLine($"VER_REPORT_NOT_PERSISTED ({ex.GetType().Name}). This run gives no result.");
        return 20;
    }

    Console.WriteLine($"Status: {report.Overall.Wire()}   Authenticity: {report.Authenticity.Wire()}   Profile: {report.Profile.ToString().ToUpperInvariant()}");
    Console.WriteLine($"Entries to sequence {report.TipSequence}. Checkpoints {report.CheckpointCount}. Decisions checked {report.DecisionsChecked}, in flight {report.DecisionsInFlight}. Unwitnessed entries {report.UnwitnessedEntries}.");
    Console.WriteLine("Qualifiers: " + string.Join(", ", report.Qualifiers));
    foreach (var f in report.Findings.Take(50))
    {
        Console.WriteLine($"  {f.Severity,-5} {f.Code} line={f.Line} sequence={f.Sequence} reference={f.Reference}{(f.Conditional ? " (conditional)" : string.Empty)}");
    }

    if (report.Findings.Count > 50)
    {
        Console.WriteLine($"  ... {report.Findings.Count} findings in total. All of them are in the report file.");
    }

    Console.WriteLine(VerificationReport.Statement);
    Console.WriteLine("Report: " + saved);
    return ExitCode(report.Overall);
}
catch (Exception ex)
{
    Console.Error.WriteLine($"The verifier failed ({ex.GetType().Name}). This run gives no result.");
    return 70;
}

static int ExitCode(VerificationStatus status) => status switch
{
    VerificationStatus.Valid => 0,
    VerificationStatus.Invalid => 10,
    VerificationStatus.CheckpointMismatch => 11,
    VerificationStatus.Incomplete => 12,
    VerificationStatus.Unavailable => 13,
    _ => 14,
};

static int CheckOrders(string[] args)
{
    var o = new Dictionary<string, string>(StringComparer.Ordinal);
    string[] needed = ["--ledger", "--checkpoint", "--public-key", "--key"];
    for (var i = 0; i < args.Length; i += 2)
    {
        if (i + 1 >= args.Length || !(needed.Contains(args[i]) || args[i] == "--known-tip") || !o.TryAdd(args[i], args[i + 1]))
        {
            Console.Error.WriteLine(usage);
            return 2;
        }
    }

    (long, string)? known = null;
    if (o.TryGetValue("--known-tip", out var tip))
    {
        var parts = tip.Split(':');
        if (parts.Length != 2 || !long.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var sequence) || !Hashing.IsHash(parts[1]))
        {
            Console.Error.WriteLine(usage);
            return 2;
        }

        known = (sequence, parts[1]);
    }

    if (needed.Any(n => !o.ContainsKey(n)) || !Hashing.IsHash(o["--key"]))
    {
        Console.Error.WriteLine(usage);
        return 2;
    }

    var result = OrderLedgerCheck.Run(new OrderLedgerRequest(Path.GetFullPath(o["--ledger"]), Path.GetFullPath(o["--checkpoint"]), Path.GetFullPath(o["--public-key"]), o["--key"], known));
    Console.WriteLine($"Status: {result.Status.Wire()}{(result.Problem is null ? string.Empty : "   Problem: " + result.Problem)}");
    Console.WriteLine($"Entries: {result.Entries}. Signed checkpoint at sequence: {result.CheckpointSequence?.ToString(CultureInfo.InvariantCulture) ?? "none"}.");
    if (result.Status == VerificationStatus.Valid && result.Entries > 0)
    {
        Console.WriteLine($"Keep this line away from the server and give it to the next check: --known-tip {result.Entries - 1}:{result.TipHash}");
    }

    Console.WriteLine("This checks the ledger against its checkpoint. It does not compare it with the orders in the database.");
    return ExitCode(result.Status);
}
