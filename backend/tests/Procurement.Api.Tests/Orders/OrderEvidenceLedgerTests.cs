using System.Security.Cryptography;
using Procurement.AuditLedgerWriter;
using SuperSemantics.Vsl;

namespace Procurement.Api.Tests.Orders;

/// <summary>
/// Two sets of tests about the same weaknesses. "Library" tests show what SuperSemantics.Vsl 0.2.0 does, used unchanged: they document findings, and fail if a later
/// version behaves differently. "Guarded" tests show what the order evidence ledger does about each one in this application. The library itself is not fixed.
/// </summary>
public sealed class OrderEvidenceLedgerTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("order-ledger-test-").FullName;
    private readonly TestSigner _signer = new();

    public void Dispose()
    {
        _signer.Dispose();
        Directory.Delete(_folder, true);
    }

    private string Ledger => Path.Combine(_folder, "evidence", "ledger.jsonl");

    private string Checkpoint => Path.Combine(_folder, "checkpoint", "checkpoint.json");

    private OrderEvidenceLedger Guarded(TimeSpan? wait = null) => new(new OrderLedgerSettings(Ledger, Checkpoint, wait ?? TimeSpan.FromSeconds(5)), _signer, TimeProvider.System);

    private static Dictionary<string, object?> Event(string id, object? extra = null, string key = "outcome") => new(StringComparer.Ordinal)
    {
        ["eventId"] = id, ["eventType"] = "Test", ["orderVersion"] = 1L, [key] = extra ?? "Recorded",
    };

    private Task<IReadOnlyList<OrderLedgerEntry>> AppendAsync(OrderEvidenceLedger ledger, params string[] ids) =>
        ledger.AppendAsync("PO-000001", ids.Select(i => (IReadOnlyDictionary<string, object?>)Event(i)).ToList(), null);

    private async Task<OrderLedgerVerification> VerifyAsync(long? highest = null) => (await Guarded().ReadAsync(["PO-000001"], highest)).Verification;

    private async Task<string> RefusedAsync(Func<Task> work)
    {
        var before = File.Exists(Ledger) ? File.ReadAllBytes(Ledger) : null;
        var refused = await Assert.ThrowsAsync<OrderLedgerException>(work);
        Assert.Equal(before, File.Exists(Ledger) ? File.ReadAllBytes(Ledger) : null);
        Assert.DoesNotContain(_folder, refused.Message);
        return refused.Code;
    }

    private string Plain(string name) => Path.Combine(_folder, name);

    private static void Write(string path, object value) =>
        new VerbaLedger(new JsonlLedgerStore(path)).Write(LedgerEntryType.Monitor, "test", payload: new Dictionary<string, object?> { ["v"] = value });

    private static bool Verifies(string path)
    {
        try
        {
            return new VerbaLedger(new JsonlLedgerStore(path)).VerifyIntegrity();
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------- requests ----------

    [Fact]
    public async Task An_order_and_a_request_have_fields_of_their_own_and_neither_can_be_written_as_the_other()
    {
        var ledger = Guarded();
        await AppendAsync(ledger, "a");
        Dictionary<string, object?> Request(string id, string key, object value) => new(StringComparer.Ordinal) { ["eventId"] = id, ["eventType"] = "Test", [key] = value };

        await ledger.AppendAsync("REQ-1", [Request("b", "costCentre", "MFG-001")], null);
        foreach (var (subject, key, value) in new (string, string, object)[] { ("PO-000001", "costCentre", "MFG-001"), ("PO-000001", "requestId", "REQ-1"), ("REQ-1", "orderNumber", "PO-000001"), ("REQ-1", "orderVersion", 1L), ("REQ-1", "message", "what somebody wrote") })
        {
            Assert.Equal(OrderLedgerCodes.PayloadInvalid, await RefusedAsync(() => ledger.AppendAsync(subject, [Request("c", key, value)], null)));
        }

        var (_, orders) = await ledger.ReadAsync(["PO-000001"], null);
        Assert.Equal(["PO-000001"], orders.Keys); // whoever does not ask for requests does not get them
        var (verification, all) = await ledger.ReadAsync(["PO-000001"], null, withRequests: true);
        Assert.Equal((true, 2), (verification.Sound, verification.Entries));
        Assert.Equal(("REQ-1", OrderEvidenceLedger.RequestPayloadSchema), (all["REQ-1"].Single().Payload["requestId"], all["REQ-1"].Single().Payload["schema"]));
        Assert.Equal(("PO-000001", OrderEvidenceLedger.PayloadSchema), (all["PO-000001"].Single().Payload["orderNumber"], all["PO-000001"].Single().Payload["schema"]));
    }

    // ---------- a crash between two steps ----------

    [Fact]
    public async Task After_a_crash_between_the_entry_and_its_checkpoint_the_entry_is_kept_and_never_written_twice()
    {
        await AppendAsync(Guarded(), "a");
        _signer.FailAfter = 1; // the statement about what is going to be written succeeds, the checkpoint after it does not
        await Assert.ThrowsAnyAsync<Exception>(() => AppendAsync(Guarded(), "b"));
        _signer.FailAfter = null;

        var restarted = Guarded();
        var (between, entries) = await restarted.ReadAsync(["PO-000001"], 0);
        var again = await AppendAsync(restarted, "b", "c");

        Assert.True(between.Sound, between.Problem);
        Assert.Equal((2, 0L), (between.Entries, between.CheckpointSequence!.Value)); // "b" is there, and the checkpoint does not reach it yet
        Assert.Equal(["a", "b"], entries["PO-000001"].Select(e => e.Payload["eventId"]));
        Assert.Equal([1, 2], again.Select(e => e.Sequence));
        var after = await VerifyAsync(2);
        Assert.True(after.Sound, after.Problem);
        Assert.Equal((3, 2L), (after.Entries, after.CheckpointSequence!.Value));
    }

    // ---------- what is normal ----------

    [Fact]
    public async Task Entries_are_appended_read_back_and_written_only_once()
    {
        var ledger = Guarded();
        var first = await AppendAsync(ledger, "a", "b");
        var again = await AppendAsync(ledger, "a", "b");
        var more = await AppendAsync(Guarded(), "b", "c"); // a new process

        Assert.Equal([0, 1], first.Select(e => e.Sequence));
        Assert.Equal(first.Select(e => e.EntryId), again.Select(e => e.EntryId));
        Assert.Equal([1, 2], more.Select(e => e.Sequence));
        var (verification, entries) = await Guarded().ReadAsync(["PO-000001"], 2);
        Assert.True(verification.Sound, verification.Problem);
        Assert.Equal(3, verification.Entries);
        Assert.Equal(2, verification.CheckpointSequence);
        Assert.Equal(3, entries["PO-000001"].Count);
    }

    [Fact]
    public async Task Nothing_recorded_yet_is_not_called_verified()
    {
        var verification = await VerifyAsync();

        Assert.False(verification.Sound);
        Assert.Equal(OrderLedgerCodes.NothingRecorded, verification.Problem);
        Assert.False(File.Exists(Ledger));
    }

    // ---------- finding: values that cannot be verified afterwards are accepted ----------

    /// <summary>Named, not passed as data: the test runner would quietly repair a broken string on its way to the test.</summary>
    private static object Unverifiable(string kind) => kind == "not-a-number" ? double.NaN : "broken " + (char)0xD800;

    [Theory]
    [InlineData("not-a-number")]
    [InlineData("broken-unicode")]
    public void Library_accepts_a_value_that_it_then_cannot_verify(string kind)
    {
        var path = Plain("library.jsonl");

        Write(path, Unverifiable(kind));

        Assert.False(Verifies(path));
    }

    [Theory]
    [InlineData("not-a-number")]
    [InlineData("broken-unicode")]
    public async Task Guarded_refuses_the_value_before_the_library_sees_it(string kind)
    {
        await AppendAsync(Guarded(), "a");

        Assert.Equal(OrderLedgerCodes.PayloadInvalid, await RefusedAsync(() => Guarded().AppendAsync("PO-000001", [Event("b", Unverifiable(kind))], null)));
        Assert.True((await VerifyAsync()).Sound);
    }

    [Theory]
    [InlineData("free text that is not on the list", "comment")]
    [InlineData("line\nbreak", "outcome")]
    public async Task Guarded_writes_only_the_known_keys_and_plain_text(string value, string key) =>
        Assert.Equal(OrderLedgerCodes.PayloadInvalid, await RefusedAsync(() => Guarded().AppendAsync("PO-000001", [Event("b", value, key)], null)));

    // ---------- finding: a missing final newline lets two entries be glued together ----------

    [Fact]
    public void Library_appends_onto_a_line_without_an_end()
    {
        var path = Plain("library.jsonl");
        Write(path, "one");
        File.WriteAllText(path, File.ReadAllText(path).TrimEnd('\r', '\n'));

        Write(path, "two");

        Assert.False(Verifies(path));
    }

    [Fact]
    public async Task Guarded_does_not_append_onto_a_line_without_an_end()
    {
        await AppendAsync(Guarded(), "a");
        File.WriteAllText(Ledger, File.ReadAllText(Ledger).TrimEnd('\r', '\n'));

        Assert.Equal(OrderLedgerCodes.Invalid, await RefusedAsync(() => AppendAsync(Guarded(), "b")));
    }

    // ---------- finding: writing continues after earlier entries were changed ----------

    [Fact]
    public void Library_extends_a_chain_that_is_already_broken()
    {
        var path = Plain("library.jsonl");
        Write(path, "one");
        Write(path, "two");
        File.WriteAllText(path, File.ReadAllText(path).Replace("\"one\"", "\"1ne\"", StringComparison.Ordinal));

        Write(path, "three"); // no objection

        Assert.False(Verifies(path));
        Assert.Equal(3, File.ReadAllLines(path).Length);
    }

    [Fact]
    public async Task Guarded_stops_writing_when_an_earlier_entry_was_changed()
    {
        var ledger = Guarded();
        await AppendAsync(ledger, "a", "b"); // the same object has already checked these once
        File.WriteAllText(Ledger, File.ReadAllText(Ledger).Replace("\"Recorded\"", "\"Approved\"", StringComparison.Ordinal));

        Assert.Equal(OrderLedgerCodes.Invalid, await RefusedAsync(() => AppendAsync(ledger, "c")));
        Assert.Equal(OrderLedgerCodes.Invalid, (await VerifyAsync()).Problem);
    }

    // ---------- finding: cut-off entries are not noticed ----------

    [Fact]
    public void Library_calls_a_ledger_without_its_last_entries_valid()
    {
        var path = Plain("library.jsonl");
        Write(path, "one");
        Write(path, "two");
        Write(path, "three");

        File.WriteAllText(path, File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n')[0] + "\n");

        Assert.True(Verifies(path));
    }

    [Fact]
    public async Task Guarded_notices_cut_off_entries_by_the_checkpoint()
    {
        await AppendAsync(Guarded(), "a", "b", "c");
        File.WriteAllText(Ledger, File.ReadAllText(Ledger).Split('\n')[0] + "\n");

        Assert.Equal(OrderLedgerCodes.Truncated, (await VerifyAsync()).Problem);
        Assert.Equal(OrderLedgerCodes.Truncated, await RefusedAsync(() => AppendAsync(Guarded(), "d")));
    }

    [Fact]
    public async Task Guarded_notices_an_old_ledger_and_checkpoint_put_back_by_the_database_witness()
    {
        await AppendAsync(Guarded(), "a");
        var (oldLedger, oldCheckpoint) = (File.ReadAllBytes(Ledger), File.ReadAllBytes(Checkpoint));
        await AppendAsync(Guarded(), "b", "c");
        File.WriteAllBytes(Ledger, oldLedger);
        File.WriteAllBytes(Checkpoint, oldCheckpoint);

        // Both files together look consistent. Only somebody who remembers a later entry can tell.
        Assert.True((await VerifyAsync()).Sound);
        Assert.Equal(OrderLedgerCodes.Truncated, (await VerifyAsync(highest: 2)).Problem);
    }

    // ---------- finding: a wrong path quietly begins an empty ledger that verifies ----------

    [Fact]
    public void Library_creates_an_empty_ledger_that_verifies_when_the_path_is_wrong()
    {
        var path = Plain("wrong.jsonl");

        Assert.True(Verifies(path));
        Assert.True(File.Exists(path));
    }

    [Fact]
    public async Task Guarded_refuses_a_missing_ledger_or_checkpoint()
    {
        await AppendAsync(Guarded(), "a");
        File.Move(Ledger, Ledger + ".away");
        Assert.Equal(OrderLedgerCodes.Missing, await RefusedAsync(() => AppendAsync(Guarded(), "b")));
        Assert.Equal(OrderLedgerCodes.Missing, (await VerifyAsync()).Problem);
        Assert.False(File.Exists(Ledger));

        File.Move(Ledger + ".away", Ledger);
        File.Delete(Checkpoint);
        Assert.Equal(OrderLedgerCodes.CheckpointMissing, await RefusedAsync(() => AppendAsync(Guarded(), "b")));
    }

    [Fact]
    public async Task Guarded_refuses_to_start_a_new_ledger_when_the_database_already_knows_one() =>
        Assert.Equal(OrderLedgerCodes.CheckpointMissing, await RefusedAsync(() => Guarded().AppendAsync("PO-000001", [Event("a")], highestKnownSequence: 0)));

    // ---------- the checkpoint itself ----------

    [Fact]
    public async Task A_checkpoint_signed_with_another_key_is_refused()
    {
        await AppendAsync(Guarded(), "a");
        using var other = new TestSigner();
        var stranger = new OrderEvidenceLedger(new OrderLedgerSettings(Ledger, Checkpoint, TimeSpan.FromSeconds(5)), other, TimeProvider.System);

        Assert.Equal(OrderLedgerCodes.CheckpointInvalid, (await stranger.ReadAsync(["PO-000001"], null)).Verification.Problem);
    }

    [Fact]
    public async Task Entries_written_past_this_class_are_not_accepted()
    {
        await AppendAsync(Guarded(), "a");
        new VerbaLedger(new JsonlLedgerStore(Ledger)).Write(LedgerEntryType.Monitor, "someone-else", payload: new Dictionary<string, object?> { ["eventId"] = "smuggled" });

        var problem = (await VerifyAsync()).Problem;

        Assert.Contains(problem, new[] { OrderLedgerCodes.UnexpectedEntries, OrderLedgerCodes.Invalid }); // Invalid where the library writes other line ends
        await Assert.ThrowsAsync<OrderLedgerException>(() => AppendAsync(Guarded(), "b"));
    }

    // ---------- finding: a blocked write waits, with a time limit that cannot be set ----------

    [Fact]
    public async Task Guarded_gives_up_after_its_own_time_limit_when_another_writer_holds_the_ledger()
    {
        await AppendAsync(Guarded(), "a");
        using var held = AuditLedger.Format.DurableFile.TakeGate(Ledger + ".gate", TimeSpan.FromSeconds(1));
        Assert.NotNull(held);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        Assert.Equal(OrderLedgerCodes.Busy, await RefusedAsync(() => AppendAsync(Guarded(TimeSpan.FromMilliseconds(200)), "b")));

        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), watch.Elapsed.ToString());
    }

    [Fact]
    public async Task Many_writers_at_once_leave_one_unbroken_chain()
    {
        await AppendAsync(Guarded(), "start");
        var shared = Guarded(TimeSpan.FromSeconds(30));

        await Task.WhenAll(Enumerable.Range(0, 20).Select(i => Task.Run(() => AppendAsync(i % 2 == 0 ? shared : Guarded(TimeSpan.FromSeconds(30)), "e" + i))));

        var verification = await VerifyAsync(highest: 20);
        Assert.True(verification.Sound, verification.Problem);
        Assert.Equal(21, verification.Entries);
    }

    private sealed class TestSigner : IOrderSigner, IDisposable
    {
        private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly string _id = Guid.NewGuid().ToString("N");

        public string KeyId => _id;

        /// <summary>How many more signatures work. Null: all.</summary>
        public int? FailAfter { get; set; }

        public byte[] Sign(byte[] data) => FailAfter is { } left && (FailAfter = left - 1) < 0 ? throw new CryptographicException("The process stopped here.") : _key.SignData(data, HashAlgorithmName.SHA256);

        public bool Verify(string keyId, byte[] data, byte[] signature) => keyId == _id && _key.VerifyData(data, signature, HashAlgorithmName.SHA256);

        public void Dispose() => _key.Dispose();
    }
}
