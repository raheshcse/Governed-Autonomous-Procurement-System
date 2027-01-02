using System.Security.Cryptography;
using AuditLedger.Format;
using Procurement.AuditLedgerWriter;
using Procurement.AuditOps;

namespace Procurement.AuditTrail.Tests;

/// <summary>The order evidence ledger, its checkpoint and the public keys in a backup, and back again.</summary>
public sealed class OrderEvidenceBackupTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("order-backup-").FullName;
    private readonly Signer _signer = new();

    public OrderEvidenceBackupTests()
    {
        Directory.CreateDirectory(Keys);
        File.WriteAllText(Path.Combine(Keys, _signer.KeyId + ".pub.pem"), _signer.PublicPem);
        File.WriteAllBytes(Path.Combine(Keys, "signing.key"), RandomNumberGenerator.GetBytes(200));
    }

    public void Dispose()
    {
        _signer.Dispose();
        Directory.Delete(_folder, true);
    }

    private sealed class Signer : IOrderSigner, IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);

        public string KeyId => Hashing.Sha256Hex(_key.ExportSubjectPublicKeyInfo());

        public string PublicPem => _key.ExportSubjectPublicKeyInfoPem();

        public byte[] Sign(byte[] data) => _key.SignData(data, HashAlgorithmName.SHA256);

        public bool Verify(string keyId, byte[] data, byte[] signature) => keyId == KeyId && _key.VerifyData(data, signature, HashAlgorithmName.SHA256);

        public void Dispose() => _key.Dispose();
    }

    private string Ledger => Path.Combine(_folder, "orders", "ledger.jsonl");

    private string Checkpoint => Path.Combine(_folder, "elsewhere", "checkpoint.json");

    private string Keys => Path.Combine(_folder, "keys");

    private string Backup => Path.Combine(_folder, "backup");

    private OrderEvidenceLedger Open() => new(new OrderLedgerSettings(Ledger, Checkpoint, TimeSpan.FromSeconds(5)), _signer, TimeProvider.System);

    private BackupSource Source => new() { OrderLedgerFile = Ledger, OrderCheckpointFile = Checkpoint, OrderKeyFolder = Keys };

    private Task WriteAsync(params string[] ids) => Open().AppendAsync("PO-000001",
        ids.Select(i => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["eventId"] = i, ["eventType"] = "OrderCreated" }).ToList(), null);

    private async Task<OrderLedgerVerification> CheckAsync(long? highest) => (await Open().ReadAsync(["PO-000001"], highest)).Verification;

    private void Lose()
    {
        Directory.Delete(Path.GetDirectoryName(Ledger)!, true);
        Directory.Delete(Path.GetDirectoryName(Checkpoint)!, true);
    }

    [Fact]
    public async Task Ledger_and_checkpoint_come_back_sound_and_the_signing_key_is_never_copied()
    {
        await WriteAsync("a", "b", "c");

        var manifest = AuditBackup.Create(Source, Backup, DateTimeOffset.UtcNow);

        Assert.Equal(["ordercheckpoint/checkpoint.json", "orderkeys/" + _signer.KeyId + ".pub.pem", "orderledger/ledger.jsonl"], manifest.Items.Select(i => i.Name).Order(StringComparer.Ordinal));
        Assert.True(AuditBackup.OrderLedgerChainIsWhole(Backup, manifest));
        Lose();
        File.Delete(Path.Combine(Keys, _signer.KeyId + ".pub.pem"));
        AuditBackup.Restore(Backup, null, manifest.Digest(), keepExisting: false, DateTimeOffset.UtcNow);
        var check = await CheckAsync(2);
        Assert.True(check.Sound, check.Problem);
        Assert.Equal(3, check.Entries);
        await WriteAsync("d"); // and the work goes on
        Assert.True((await CheckAsync(3)).Sound);
    }

    [Fact]
    public async Task What_was_recorded_after_the_backup_is_noticed_because_the_database_knows_it()
    {
        await WriteAsync("a");
        var manifest = AuditBackup.Create(Source, Backup, DateTimeOffset.UtcNow);
        await WriteAsync("b");
        Lose();

        AuditBackup.Restore(Backup, null, manifest.Digest(), keepExisting: true, DateTimeOffset.UtcNow);

        Assert.Equal(OrderLedgerCodes.Truncated, (await CheckAsync(1)).Problem);
    }

    [Fact]
    public async Task A_restore_never_overwrites_a_ledger_that_is_still_there()
    {
        await WriteAsync("a");
        var manifest = AuditBackup.Create(Source, Backup, DateTimeOffset.UtcNow);
        await WriteAsync("b");
        var now = File.ReadAllBytes(Ledger);

        Assert.Equal("OPS_RESTORE_WOULD_OVERWRITE", Assert.Throws<OperationRefusedException>(() => AuditBackup.Restore(Backup, null, manifest.Digest(), false, DateTimeOffset.UtcNow)).Code);
        Assert.Equal(now, File.ReadAllBytes(Ledger));
    }

    [Fact]
    public async Task Half_a_pair_is_refused_and_a_damaged_ledger_is_copied_and_said_to_be_damaged()
    {
        await WriteAsync("a", "b");
        Assert.Equal("OPS_ORDER_LEDGER_AND_CHECKPOINT_TOGETHER", Assert.Throws<OperationRefusedException>(() => AuditBackup.Create(Source with { OrderCheckpointFile = null }, Backup, DateTimeOffset.UtcNow)).Code);
        Assert.Equal("OPS_BACKUP_SOURCE_MISSING", Assert.Throws<OperationRefusedException>(() => AuditBackup.Create(Source with { OrderLedgerFile = Ledger + "x" }, Backup, DateTimeOffset.UtcNow)).Code);
        File.WriteAllText(Ledger, File.ReadAllText(Ledger).Replace("OrderCreated", "OrderChanged", StringComparison.Ordinal));

        var manifest = AuditBackup.Create(Source, Backup, DateTimeOffset.UtcNow);

        Assert.False(AuditBackup.OrderLedgerChainIsWhole(Backup, manifest));
        Assert.Null(AuditBackup.OrderLedgerChainIsWhole(Backup, manifest with { Items = [] }));
    }

    [Fact]
    public async Task The_operator_tool_copies_checks_and_restores_the_order_evidence()
    {
        await WriteAsync("a", "b");
        Task<(int Exit, string Output)> Ops(params string[] a) => TrailWorld.RunAsync("Procurement.AuditOps", null, a);

        var made = await Ops("backup", "--out", Backup, "--order-ledger", Ledger, "--order-checkpoint", Checkpoint, "--order-keys", Keys);
        Assert.True(made.Exit == 0, made.Output);
        var sha = System.Text.RegularExpressions.Regex.Match(made.Output, "Manifest SHA-256: ([0-9a-f]{64})").Groups[1].Value;
        Assert.Equal(0, (await Ops("verify-backup", "--backup", Backup, "--manifest-sha256", sha)).Exit);
        Lose();
        File.Delete(Path.Combine(Keys, _signer.KeyId + ".pub.pem"));
        var back = await Ops("restore", "--backup", Backup, "--to-original", "yes", "--manifest-sha256", sha);
        Assert.True(back.Exit == 0, back.Output);
        Assert.True((await CheckAsync(1)).Sound);

        File.WriteAllText(Ledger, File.ReadAllText(Ledger).Replace("OrderCreated", "OrderChanged", StringComparison.Ordinal));
        var damaged = await Ops("backup", "--out", Backup + "-2", "--order-ledger", Ledger, "--order-checkpoint", Checkpoint);
        Assert.Equal(34, damaged.Exit);
        Assert.Contains("order evidence ledger is damaged", damaged.Output);
    }
}
