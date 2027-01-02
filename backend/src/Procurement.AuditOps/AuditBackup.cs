using System.Numerics;
using System.Text;
using AuditLedger.Format;
using Microsoft.Data.Sqlite;
using Procurement.AuditLedgerWriter;

namespace Procurement.AuditOps;

/// <summary>What to copy. The custody folder stands for the ledger too: its identity record says where the ledger is. A part that is not named is not copied.</summary>
public sealed record BackupSource
{
    public string? ProcurementDatabase { get; init; }

    public string? AuditDatabase { get; init; }

    /// <summary>Accounts, scopes and security events (Phase 10).</summary>
    public string? IdentityDatabase { get; init; }

    public string? CustodyFolder { get; init; }

    public string? CheckpointsFolder { get; init; }

    public string? RegistryFile { get; init; }

    public string? ReportsFolder { get; init; }

    public string? IncidentsFile { get; init; }

    /// <summary>The order evidence ledger. It is only of use together with its checkpoint, so both are named or neither.</summary>
    public string? OrderLedgerFile { get; init; }

    public string? OrderCheckpointFile { get; init; }

    /// <summary>Only the public keys (*.pub.pem) are copied from here. They are needed to check old signatures. The signing key itself has its own procedure.</summary>
    public string? OrderKeyFolder { get; init; }
}

public sealed record BackupItem(string Name, string OriginalPath, long SizeBytes, string Sha256);

public sealed record BackupManifest(DateTimeOffset CreatedAt, string? LedgerId, bool LedgerSound, IReadOnlyList<BackupItem> Items)
{
    public const string FileName = "backup-manifest.json";

    /// <summary>The fingerprint of the manifest. Keep it somewhere else than the backup: whoever can change the backup can also change its manifest.</summary>
    public string Digest() => Hashing.Sha256Hex(Encoding.ASCII.GetBytes(ToJson()));

    public string ToJson() => CanonicalJson.Text(new Dictionary<string, object?>
    {
        ["backupVersion"] = 1L, ["createdAt"] = Times.Text(CreatedAt), ["ledgerId"] = LedgerId, ["ledgerSound"] = LedgerSound,
        ["items"] = Items.Select(i => (object?)new Dictionary<string, object?> { ["name"] = i.Name, ["originalPath"] = i.OriginalPath, ["sizeBytes"] = i.SizeBytes, ["sha256"] = i.Sha256 }).ToList(),
    });

    public static BackupManifest Read(string folder)
    {
        try
        {
            var m = StrictJson.ParseObject(DurableFile.ReadShared(Path.Combine(folder, FileName)));
            if (m["backupVersion"] is not BigInteger { IsOne: true })
            {
                throw new OperationRefusedException("OPS_BACKUP_NOT_INTACT");
            }

            return new BackupManifest(Times.Parse((string)m["createdAt"]!), m["ledgerId"] as string, m["ledgerSound"] is true, ((List<object?>)m["items"]!).Select(o => (Dictionary<string, object?>)o!)
                .Select(i => new BackupItem((string)i["name"]!, (string)i["originalPath"]!, (long)(BigInteger)i["sizeBytes"]!, (string)i["sha256"]!)).ToList());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StrictFormatException or KeyNotFoundException or InvalidCastException or NullReferenceException or FormatException or OverflowException)
        {
            throw new OperationRefusedException("OPS_BACKUP_NOT_INTACT");
        }
    }
}

public sealed record RestoreResult(IReadOnlyList<string> Restored, bool Quarantined);

/// <summary>
/// Phase 9: copies everything that is needed to go on after a disk is lost, checks the copy, and puts it back. Private keys are never copied; they have their own procedure.
///
/// Rules: nothing is ever overwritten, neither by a backup nor by a restore. While the copy is made the ledger writer is kept out, so ledger, custody files and register belong
/// together; decisions in that time are answered normally and reach the ledger later with complete-late. A restored ledger is ALWAYS under quarantine: what happened after the backup
/// (new records, but also a stop that was placed) is not in it, so two people have to look before writing goes on.
/// </summary>
public static class AuditBackup
{
    /// <summary>The operator's word that this system has no ledger.</summary>
    public const string NoLedger = "none";

    public const string RestoredReason = "RESTORED_FROM_BACKUP";

    private const string OrderLedgerGroup = "orderledger/";
    private const string OrderCheckpointGroup = "ordercheckpoint/";

    private static readonly TimeSpan GateLimit = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Whether the copied order ledger is a whole, unbroken chain. Null when the backup has none. It does not check the checkpoint's signature: the application does, when it uses the files.
    /// </summary>
    public static bool? OrderLedgerChainIsWhole(string folder, BackupManifest manifest)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        return manifest.Items.FirstOrDefault(i => i.Name.StartsWith(OrderLedgerGroup, StringComparison.Ordinal)) is { } item
            ? LedgerScan.Read(DurableFile.ReadShared(Path.Combine(folder, item.Name)), new LedgerScanLimits(MaxFileBytes: 1024L * 1024 * 1024)) is { IsClean: true }
            : null;
    }

    public static BackupManifest Create(BackupSource source, string folder, DateTimeOffset now)
    {
        folder = Path.GetFullPath(folder);
        if (Directory.Exists(folder) && Directory.EnumerateFileSystemEntries(folder).Any())
        {
            throw new OperationRefusedException("OPS_BACKUP_FOLDER_NOT_EMPTY");
        }

        // The databases are checked before anything is made: SQLite would create a missing file.
        foreach (var database in new[] { source.ProcurementDatabase, source.AuditDatabase, source.IdentityDatabase }.OfType<string>())
        {
            RequireFile(database);
        }

        if ((source.OrderLedgerFile is null) != (source.OrderCheckpointFile is null))
        {
            throw new OperationRefusedException("OPS_ORDER_LEDGER_AND_CHECKPOINT_TOGETHER");
        }

        foreach (var file in new[] { source.OrderLedgerFile, source.OrderCheckpointFile }.OfType<string>())
        {
            RequireFile(file);
        }

        // It holds business data, and it is not encrypted. On Windows the parent folder's permissions apply.
        _ = OperatingSystem.IsWindows() ? Directory.CreateDirectory(folder) : Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var items = new List<BackupItem>();
        string? ledgerId = null;
        var sound = false;
        IDisposable? writerGate = null;
        try
        {
            if (source.CustodyFolder is { } custodyFolder)
            {
                var custody = new LedgerCustody(custodyFolder);
                if (!Directory.Exists(custodyFolder) || !Files(custodyFolder).Any())
                {
                    throw new OperationRefusedException("OPS_NO_LEDGER_IDENTITY");
                }

                writerGate = DurableFile.TakeGate(custody.GatePath, GateLimit) ?? throw new OperationRefusedException("OPS_LEDGER_IN_USE");
                foreach (var file in Files(custodyFolder))
                {
                    Add("custody/" + Path.GetFileName(file), file, DurableFile.ReadShared(file));
                }

                // From here on nothing may stop the backup because something is broken: broken files are evidence. What cannot be read makes the ledger "not sound".
                var identity = Readable(custody.Identity);
                ledgerId = identity?.LedgerId;
                var limits = new LedgerScanLimits(MaxFileBytes: 1024L * 1024 * 1024); // a full ledger is a little larger than the writer accepts, and it needs a backup most of all
                var snapshot = identity is null ? null : LedgerSnapshot.Take(identity.LedgerPath, limits);
                if (snapshot is { FailureCode: null })
                {
                    var scan = LedgerScan.Read(snapshot.Bytes, limits);
                    sound = (scan.IsClean || scan.IsEmpty) && Readable(custody.Tip) is { } tip && GovernanceAuditLedgerWriter.TipFits(tip, scan);
                    Add("ledger/" + Path.GetFileName(identity!.LedgerPath), identity.LedgerPath, snapshot.Bytes);
                }
            }

            if (source.AuditDatabase is { } audit)
            {
                AddDatabase("databases/governance-audit.db", audit);
            }

            if (source.ProcurementDatabase is { } procurement)
            {
                AddDatabase("databases/procurement.db", procurement);
            }

            if (source.IdentityDatabase is { } identities)
            {
                AddDatabase("databases/identity.db", identities);
            }

            // After the procurement database on purpose: a ledger that knows more than the database is usable and shows the extra entries, one that knows less is refused.
            if (source.OrderLedgerFile is { } orderLedger && source.OrderCheckpointFile is { } orderCheckpoint)
            {
                using var gate = Gate(orderLedger + ".gate"); // the same gate as the order workflow: ledger and checkpoint belong together
                Add(OrderLedgerGroup + Path.GetFileName(orderLedger), orderLedger, DurableFile.ReadShared(orderLedger));
                Add(OrderCheckpointGroup + Path.GetFileName(orderCheckpoint), orderCheckpoint, DurableFile.ReadShared(orderCheckpoint));
            }

            foreach (var file in source.OrderKeyFolder is { } keys ? Directory.EnumerateFiles(keys, "*.pub.pem").Order(StringComparer.Ordinal) : Enumerable.Empty<string>())
            {
                Add("orderkeys/" + Path.GetFileName(file), file, DurableFile.ReadShared(file));
            }

            foreach (var file in source.CheckpointsFolder is { } c ? Files(c) : [])
            {
                AddShared("checkpoints/", file);
            }

            if (source.RegistryFile is { } registry)
            {
                RequireFile(registry);
                AddShared("registry/", registry);
            }

            if (source.ReportsFolder is { } reports)
            {
                using var gate = Gate(Path.Combine(reports, "reports.gate"));
                foreach (var file in Files(reports))
                {
                    Add("reports/" + Path.GetFileName(file), file, DurableFile.ReadShared(file));
                }
            }

            if (source.IncidentsFile is { } incidents)
            {
                RequireFile(incidents);
                using var gate = Gate(incidents + ".gate");
                Add("incidents/" + Path.GetFileName(incidents), incidents, DurableFile.ReadShared(incidents));
                if (File.Exists(incidents + ".head"))
                {
                    Add("incidents/" + Path.GetFileName(incidents) + ".head", incidents + ".head", DurableFile.ReadShared(incidents + ".head"));
                }

                foreach (var torn in Directory.EnumerateFiles(Path.GetDirectoryName(Path.GetFullPath(incidents))!, Path.GetFileName(incidents) + ".torn-*"))
                {
                    Add("incidents/" + Path.GetFileName(torn), torn, DurableFile.ReadShared(torn)); // pieces that were set aside are evidence too
                }
            }
        }
        finally
        {
            writerGate?.Dispose();
        }

        // The manifest comes last. A folder without one is an unfinished backup.
        var manifest = new BackupManifest(now, ledgerId, sound, items);
        DurableFile.Replace(Path.Combine(folder, BackupManifest.FileName), Encoding.ASCII.GetBytes(manifest.ToJson()));
        return manifest;

        void AddShared(string group, string file)
        {
            using var gate = Gate(file + ".gate");
            Add(group + Path.GetFileName(file), file, DurableFile.ReadShared(file));
        }

        void Add(string name, string original, byte[] bytes)
        {
            if (LooksLikePrivateKey(bytes))
            {
                throw new OperationRefusedException("OPS_PRIVATE_KEY_IN_BACKUP");
            }

            if (!IsSafeName(name) || items.Any(i => string.Equals(i.Name, name, StringComparison.OrdinalIgnoreCase)))
            {
                throw new OperationRefusedException("OPS_BACKUP_NAME_NOT_SUPPORTED"); // it could not be restored on every system. Better to know now
            }

            WriteNew(Path.Combine(folder, name), bytes);
            items.Add(new BackupItem(name, Path.GetFullPath(original), bytes.LongLength, Hashing.Sha256Hex(bytes)));
        }

        void AddDatabase(string name, string original)
        {
            var target = Path.Combine(folder, name);
            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            CopyDatabase(original, target);
            RequireSoundDatabase(target);
            var bytes = DurableFile.ReadShared(target);
            items.Add(new BackupItem(name, Path.GetFullPath(original), bytes.LongLength, Hashing.Sha256Hex(bytes)));
        }
    }

    /// <summary>Checks that every file is there, unchanged, and that nothing was added. With <paramref name="manifestSha256"/>, also that the manifest is the one that was noted when the backup was made.</summary>
    public static BackupManifest Verify(string folder, string? manifestSha256)
    {
        folder = Path.GetFullPath(folder);
        var manifest = BackupManifest.Read(folder);
        if (manifestSha256 is not null && !string.Equals(manifest.Digest(), manifestSha256, StringComparison.Ordinal))
        {
            throw new OperationRefusedException("OPS_BACKUP_MANIFEST_DIFFERS");
        }

        var names = manifest.Items.Select(i => i.Name).ToList();
        var there = Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Select(f => Path.GetRelativePath(folder, f).Replace('\\', '/')).Where(f => f != BackupManifest.FileName);
        if (names.Distinct(StringComparer.OrdinalIgnoreCase).Count() != names.Count || !names.All(IsSafeName) || !names.Order(StringComparer.Ordinal).SequenceEqual(there.Order(StringComparer.Ordinal)))
        {
            throw new OperationRefusedException("OPS_BACKUP_NOT_INTACT");
        }

        foreach (var item in manifest.Items)
        {
            var bytes = DurableFile.ReadShared(Path.Combine(folder, item.Name));
            if (bytes.LongLength != item.SizeBytes || Hashing.Sha256Hex(bytes) != item.Sha256)
            {
                throw new OperationRefusedException("OPS_BACKUP_NOT_INTACT");
            }
        }

        return manifest;
    }

    /// <summary>
    /// Puts the files back. With <paramref name="targetFolder"/> they go into a new, empty folder, to look at them or to practise. Without it they go to the places they came from. Refused when any
    /// of them exists: move the damaged files aside first, they may be evidence. With <paramref name="keepExisting"/> a file that is still there stays, and only what is missing comes back.
    /// Wherever they go, custody files come back with a NEW quarantine: a practice folder can be a live folder by mistake, and approvals that fitted an older quarantine must not fit this one.
    /// </summary>
    public static RestoreResult Restore(string folder, string? targetFolder, string? manifestSha256, bool keepExisting, DateTimeOffset now, string? custodyInUse = null)
    {
        folder = Path.GetFullPath(folder);
        if (targetFolder is null && manifestSha256 is null)
        {
            throw new OperationRefusedException("OPS_MANIFEST_SHA256_NEEDED"); // the manifest says where files go. Without the noted fingerprint it could send them anywhere
        }

        if (targetFolder is not null && (keepExisting || (Directory.Exists(targetFolder) && Directory.EnumerateFileSystemEntries(targetFolder).Any())))
        {
            throw new OperationRefusedException("OPS_RESTORE_FOLDER_NOT_EMPTY");
        }

        var manifest = Verify(folder, manifestSha256);
        var plan = manifest.Items.Select(i => (Item: i, Target: targetFolder is null ? i.OriginalPath : Path.Combine(Path.GetFullPath(targetFolder), i.Name))).ToList();

        // A database's side files belong to the database that was there before. SQLite would play an old write-ahead log into the restored file.
        var sideFiles = plan.Where(p => p.Item.Name.StartsWith("databases/", StringComparison.Ordinal) && !File.Exists(p.Target)).SelectMany(p => new[] { p.Target + "-wal", p.Target + "-shm", p.Target + "-journal" });
        if (sideFiles.Any(File.Exists) || (!keepExisting && plan.Any(p => File.Exists(p.Target))))
        {
            throw new OperationRefusedException("OPS_RESTORE_WOULD_OVERWRITE");
        }

        var missing = plan.Where(p => !File.Exists(p.Target)).ToList();
        var custodyFolder = plan.FirstOrDefault(p => p.Item.Name.StartsWith("custody/", StringComparison.Ordinal)).Target is { } custodyFile ? Path.GetDirectoryName(custodyFile) : null;
        var older = missing.Any(p => p.Item.Name == "databases/governance-audit.db" || p.Item.Name.StartsWith("incidents/", StringComparison.Ordinal));

        if (older && custodyFolder is null && targetFolder is null)
        {
            // This backup knows of no ledger. Whether one is in use can only be said by the operator.
            custodyFolder = custodyInUse switch
            {
                null => throw new OperationRefusedException("OPS_RESTORE_NEEDS_CUSTODY"),
                NoLedger => null,
                _ when File.Exists(new LedgerCustody(custodyInUse).IdentityPath) => Path.GetFullPath(custodyInUse),
                _ => throw new OperationRefusedException("OPS_NO_LEDGER_IDENTITY"),
            };
        }

        // An older register, incident log or report can hide a problem just as an older ledger can. An older incident log can also hold approvals that were taken back later.
        var stop = custodyFolder is not null && (older || missing.Any(p => p.Item.Name.StartsWith("ledger/", StringComparison.Ordinal) || p.Item.Name.StartsWith("custody/", StringComparison.Ordinal) || p.Item.Name.StartsWith("reports/", StringComparison.Ordinal)));

        // The stop comes before the identity record and before the ledger. The writer refuses while either is missing, so a restore that dies half way can never leave a system that writes.
        foreach (var (item, target) in missing.Where(p => IsHistoryOrQuarantine(p.Item)))
        {
            WriteNew(target, DurableFile.ReadShared(Path.Combine(folder, item.Name)));
        }

        if (stop)
        {
            Directory.CreateDirectory(custodyFolder!);
            Stop(new LedgerCustody(custodyFolder!), manifest, now);
        }

        foreach (var (item, target) in missing.Where(p => !IsHistoryOrQuarantine(p.Item)).OrderBy(p => p.Item.Name.StartsWith("ledger/", StringComparison.Ordinal)))
        {
            WriteNew(target, DurableFile.ReadShared(Path.Combine(folder, item.Name)));
        }

        return new RestoreResult(missing.Select(p => p.Target).ToList(), stop);
    }

    private static bool IsHistoryOrQuarantine(BackupItem item) => item.Name is "custody/ledger-custody-history.jsonl" or "custody/ledger-quarantine.json";

    private static void Stop(LedgerCustody custody, BackupManifest manifest, DateTimeOffset now)
    {
        var ledger = manifest.Items.FirstOrDefault(i => i.Name.StartsWith("ledger/", StringComparison.Ordinal));
        custody.ReplaceQuarantineAfterRestore(new QuarantineRecord(manifest.LedgerId ?? Readable(custody.Identity)?.LedgerId ?? "unknown", RestoredReason, "PLACED_BY_RESTORE", now, ledger?.SizeBytes ?? 0, ledger?.Sha256 ?? LedgerCustody.NoFingerprint,
            manifest.Items.Any(i => i.Name.StartsWith("custody/", StringComparison.Ordinal)) && !manifest.LedgerSound)); // without custody files the backup says nothing about the ledger; lifting checks it again anyway
    }

    private static IEnumerable<string> Files(string folder) => Directory.EnumerateFiles(folder).Where(f => !f.EndsWith(".gate", StringComparison.Ordinal) && !f.EndsWith(".tmp", StringComparison.Ordinal)).Order(StringComparer.Ordinal).ToList();

    private static IDisposable Gate(string path) => DurableFile.TakeGate(path, GateLimit) ?? throw new OperationRefusedException("OPS_EVIDENCE_STORE_IN_USE");

    private static void RequireFile(string path)
    {
        if (!File.Exists(path))
        {
            throw new OperationRefusedException("OPS_BACKUP_SOURCE_MISSING");
        }
    }

    /// <summary>A name from the manifest becomes a path, so it may only be "group/file".</summary>
    private static bool IsSafeName(string name) => System.Text.RegularExpressions.Regex.IsMatch(name, @"^[a-z]+/[^/\\:]+\z") && !name.EndsWith("/..", StringComparison.Ordinal) && !name.EndsWith("/.", StringComparison.Ordinal);

    /// <summary>Finds keys as PEM text anywhere in a file, and small unencrypted binary (PKCS#8) key files. A key in another form is not recognised, so keys must not be kept in these folders at all.</summary>
    private static bool LooksLikePrivateKey(byte[] bytes)
    {
        if (bytes.AsSpan().IndexOf("PRIVATE KEY-----"u8) >= 0)
        {
            return true;
        }

        if (bytes.Length is 0 or > 16 * 1024 || bytes[0] != 0x30)
        {
            return false;
        }

        using var ec = System.Security.Cryptography.ECDsa.Create();
        using var rsa = System.Security.Cryptography.RSA.Create();
        return Opens(() => ec.ImportPkcs8PrivateKey(bytes, out _)) || Opens(() => rsa.ImportPkcs8PrivateKey(bytes, out _));
    }

    private static bool Opens(Action import)
    {
        try
        {
            import();
            return true;
        }
        catch (System.Security.Cryptography.CryptographicException)
        {
            return false;
        }
    }

    private static T? Readable<T>(Func<T?> read) where T : class
    {
        try
        {
            return read();
        }
        catch (CustodyException)
        {
            return null;
        }
    }

    private static void WriteNew(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(bytes);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: false);
    }

    private static SqliteConnection Open(string path, SqliteOpenMode mode)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false }.ToString());
        connection.Open();
        return connection;
    }

    private static object? Run(SqliteConnection connection, string sql)
    {
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    /// <summary>
    /// SQLite's own online copy: complete also while the application writes, and including the write-ahead log. The application may hold a short lock at the wrong moment, and SQLite's
    /// copy does not wait for it by itself, so a locked try is repeated from the start.
    /// </summary>
    private static void CopyDatabase(string original, string target)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                using var from = Open(original, SqliteOpenMode.ReadOnly);
                using var to = Open(target, SqliteOpenMode.ReadWriteCreate);
                Run(from, "PRAGMA busy_timeout=2000");
                from.BackupDatabase(to);
                Run(to, "PRAGMA journal_mode=DELETE"); // one file, nothing beside it
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && clock.Elapsed < GateLimit)
            {
                File.Delete(target);
                Thread.Sleep(50);
            }
        }
    }

    private static void RequireSoundDatabase(string path)
    {
        using var connection = Open(path, SqliteOpenMode.ReadOnly);
        if (Run(connection, "PRAGMA integrity_check") as string != "ok")
        {
            throw new OperationRefusedException("OPS_DATABASE_DAMAGED");
        }
    }
}
