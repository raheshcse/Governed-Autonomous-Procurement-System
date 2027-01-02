using System.Security.Cryptography;
using AuditLedger.Format;
using AuditLedger.Verifier;
using Procurement.AuditLedgerWriter;

namespace Procurement.AuditTrail.Tests;

/// <summary>The check of the order evidence ledger that needs neither the application nor any secret.</summary>
public sealed class OrderLedgerCheckTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("order-check-").FullName;
    private readonly Signer _signer = new();

    public OrderLedgerCheckTests() => File.WriteAllText(PublicKey, _signer.PublicPem);

    public void Dispose()
    {
        _signer.Dispose();
        Directory.Delete(_folder, true);
    }

    private sealed class Signer : IOrderSigner, IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private int _left = int.MaxValue;

        public string KeyId => KeyIds.Of(_key.ExportSubjectPublicKeyInfo());

        public string PublicPem => _key.ExportSubjectPublicKeyInfoPem();

        public void FailAfter(int signatures) => _left = signatures;

        public byte[] Sign(byte[] data) => _left-- > 0 ? _key.SignData(data, HashAlgorithmName.SHA256) : throw new OrderLedgerException(OrderLedgerCodes.AppendFailed);

        public bool Verify(string keyId, byte[] data, byte[] signature) => keyId == KeyId && _key.VerifyData(data, signature, HashAlgorithmName.SHA256);

        public void Dispose() => _key.Dispose();
    }

    private string Ledger => Path.Combine(_folder, "ledger.jsonl");

    private string Checkpoint => Path.Combine(_folder, "checkpoint.json");

    private string PublicKey => Path.Combine(_folder, "key.pub.pem");

    private Task WriteAsync(params string[] ids) => new OrderEvidenceLedger(new OrderLedgerSettings(Ledger, Checkpoint, TimeSpan.FromSeconds(5)), _signer, TimeProvider.System).AppendAsync("PO-000001",
        ids.Select(i => (IReadOnlyDictionary<string, object?>)new Dictionary<string, object?> { ["eventId"] = i, ["eventType"] = "OrderCreated" }).ToList(), null);

    private OrderLedgerResult Check((long, string)? known = null, string? key = null) => OrderLedgerCheck.Run(new OrderLedgerRequest(Ledger, Checkpoint, PublicKey, key ?? _signer.KeyId, known));

    [Fact]
    public async Task A_whole_ledger_is_valid_and_checking_it_writes_nothing()
    {
        await WriteAsync("a", "b", "c");
        var before = Directory.GetFiles(_folder).Order(StringComparer.Ordinal).ToDictionary(f => f, f => Hashing.Sha256Hex(File.ReadAllBytes(f)));

        var result = Check();

        Assert.Equal((VerificationStatus.Valid, (string?)null, 3, 2L), (result.Status, result.Problem, result.Entries, result.CheckpointSequence));
        Assert.Equal(before, Directory.GetFiles(_folder).Order(StringComparer.Ordinal).ToDictionary(f => f, f => Hashing.Sha256Hex(File.ReadAllBytes(f))));
    }

    [Fact]
    public async Task Entries_of_requests_are_in_the_same_chain_and_a_changed_or_removed_one_is_found()
    {
        var ledger = new OrderEvidenceLedger(new OrderLedgerSettings(Ledger, Checkpoint, TimeSpan.FromSeconds(5)), _signer, TimeProvider.System);
        await WriteAsync("a");
        await ledger.AppendAsync("REQ-1", [new Dictionary<string, object?> { ["eventId"] = "b", ["eventType"] = "RecommendationBlocked", ["reasonCode"] = "INV-01", ["costCentre"] = "MFG-001", ["supplierId"] = 7L }], null);
        await WriteAsync("c");
        Assert.Equal((VerificationStatus.Valid, 3), (Check().Status, Check().Entries));
        var good = File.ReadAllLines(Ledger);

        File.WriteAllText(Ledger, File.ReadAllText(Ledger).Replace("INV-01", "INV-02", StringComparison.Ordinal));
        Assert.Equal(VerificationStatus.Invalid, Check().Status);

        File.WriteAllText(Ledger, good[0] + "\n" + good[2] + "\n");
        Assert.Equal(VerificationStatus.Invalid, Check().Status);

        File.WriteAllText(Ledger, string.Join('\n', good[..2]) + "\n");
        Assert.Equal((VerificationStatus.CheckpointMismatch, "LEDGER_TRUNCATED_OR_REPLACED"), (Check().Status, Check().Problem));
    }

    [Fact]
    public async Task Changed_cut_off_and_foreign_entries_are_found()
    {
        await WriteAsync("a", "b", "c");
        var good = File.ReadAllLines(Ledger);

        File.WriteAllText(Ledger, File.ReadAllText(Ledger).Replace("OrderCreated", "OrderDeleted", StringComparison.Ordinal));
        Assert.Equal(VerificationStatus.Invalid, Check().Status);

        File.WriteAllText(Ledger, string.Join('\n', good[..2]) + "\n");
        Assert.Equal((VerificationStatus.CheckpointMismatch, "LEDGER_TRUNCATED_OR_REPLACED"), (Check().Status, Check().Problem));

        File.WriteAllText(Ledger, string.Join('\n', good) + "\n");
        var checkpoint = File.ReadAllBytes(Checkpoint);
        await WriteAsync("d");
        File.WriteAllBytes(Checkpoint, checkpoint); // the older checkpoint does not know about "d"
        Assert.Equal((VerificationStatus.CheckpointMismatch, "LEDGER_UNEXPECTED_ENTRIES"), (Check().Status, Check().Problem));

        File.Delete(Ledger);
        Assert.Equal((VerificationStatus.Unavailable, "LEDGER_MISSING"), (Check().Status, Check().Problem));
    }

    [Fact]
    public async Task Going_back_to_an_older_ledger_with_its_older_checkpoint_is_found_with_a_tip_that_was_kept_elsewhere()
    {
        await WriteAsync("a", "b");
        var (ledger, checkpoint) = (File.ReadAllBytes(Ledger), File.ReadAllBytes(Checkpoint));
        await WriteAsync("c");
        var now = Check();
        var kept = ((long)now.Entries - 1, now.TipHash!);
        Assert.Equal(VerificationStatus.Valid, Check(kept).Status);

        File.WriteAllBytes(Ledger, ledger);
        File.WriteAllBytes(Checkpoint, checkpoint);

        Assert.Equal(VerificationStatus.Valid, Check().Status); // the two files alone cannot show it
        Assert.Equal((VerificationStatus.CheckpointMismatch, "KNOWN_TIP_NOT_FOUND"), (Check(kept).Status, Check(kept).Problem));
    }

    [Fact]
    public async Task Another_key_or_a_changed_checkpoint_is_refused_even_if_the_key_file_was_replaced_too()
    {
        await WriteAsync("a");
        var expected = _signer.KeyId;
        using var other = new Signer();
        File.WriteAllText(PublicKey, other.PublicPem);
        Assert.Equal((VerificationStatus.Invalid, "CHECKPOINT_INVALID"), (Check(key: expected).Status, Check(key: expected).Problem));

        File.WriteAllText(PublicKey, _signer.PublicPem);
        File.WriteAllText(Checkpoint, File.ReadAllText(Checkpoint).Replace("\"sequence\":0", "\"sequence\":7", StringComparison.Ordinal));
        Assert.Equal(VerificationStatus.Invalid, Check().Status);
        File.WriteAllText(Checkpoint, "not json");
        Assert.Equal(VerificationStatus.Invalid, Check().Status);
        File.Delete(Checkpoint);
        Assert.Equal(VerificationStatus.Unavailable, Check().Status);
    }

    [Fact]
    public async Task A_write_that_stopped_half_way_is_unfinished_not_valid_and_not_an_attack()
    {
        await WriteAsync("a");
        _signer.FailAfter(1); // the announcement is signed, the entry is written, the final checkpoint is not
        await Assert.ThrowsAsync<OrderLedgerException>(() => WriteAsync("b"));

        Assert.Equal((VerificationStatus.Incomplete, "WRITE_NOT_FINISHED"), (Check().Status, Check().Problem));

        _signer.FailAfter(int.MaxValue);
        await WriteAsync("b", "c");
        Assert.Equal(VerificationStatus.Valid, Check().Status);
    }

    [Fact]
    public async Task The_program_gives_the_result_as_its_exit_code()
    {
        await WriteAsync("a", "b");
        string[] files = ["--ledger", Ledger, "--checkpoint", Checkpoint, "--public-key", PublicKey];
        async Task<(int Exit, string Output)> Run(params string[] more) => await TrailWorld.RunAsync("AuditLedger.Verifier", null, ["orders", .. files, .. more]);

        var (code, text) = await Run("--key", _signer.KeyId);
        Assert.Equal(0, code);
        Assert.Contains("Status: VALID", text, StringComparison.Ordinal);
        Assert.Contains("--known-tip 1:", text, StringComparison.Ordinal);
        Assert.Equal(11, (await Run("--key", _signer.KeyId, "--known-tip", "5:" + new string('a', 64))).Exit);
        Assert.Equal(10, (await Run("--key", new string('b', 64))).Exit);
        Assert.Equal(2, (await Run()).Exit); // the expected key has to be named
        Assert.Equal(2, (await Run("--key", _signer.KeyId, "--known-tip", "x")).Exit);
    }
}
