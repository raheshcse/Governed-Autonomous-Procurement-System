using System.Numerics;
using System.Security.Cryptography;
using AuditLedger.Format;

namespace AuditLedger.Verifier;

/// <summary>What to check. The key id must come from somewhere the server cannot change, otherwise a replaced key would check itself.</summary>
/// <param name="KnownTip">The end of the ledger at an earlier check, kept by the person who made it. It shows a ledger and a checkpoint that were both put back to an older state.</param>
public sealed record OrderLedgerRequest(string LedgerPath, string CheckpointPath, string PublicKeyPath, string KeyId, (long Sequence, string EntryHash)? KnownTip = null);

public sealed record OrderLedgerResult(VerificationStatus Status, string? Problem, int Entries, long? CheckpointSequence, string? TipHash);

/// <summary>
/// Checks the order evidence ledger without the application: its own reading of the files, only the public key, no database and nothing written (not even a lock).
/// It shows whether the ledger is whole and fits its signed checkpoint. It does not compare the ledger with the orders in the database, and it cannot show a change by
/// somebody who holds the signing key, except against a <see cref="OrderLedgerRequest.KnownTip"/> from an earlier check.
/// </summary>
public static class OrderLedgerCheck
{
    private const string CheckpointSchema = "order-checkpoint/1";
    private const int MaxCheckpointBytes = 64 * 1024;

    private sealed record Checkpoint(string LedgerId, long Sequence, string EntryHash, IReadOnlyList<string> Pending);

    public static OrderLedgerResult Run(OrderLedgerRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        Checkpoint checkpoint;
        try
        {
            checkpoint = Read(request);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new(VerificationStatus.Unavailable, "CHECKPOINT_OR_KEY_UNREADABLE", 0, null, null);
        }
        catch (Exception ex) when (ex is StrictFormatException or CryptographicException or ArgumentException or FormatException or InvalidCastException or KeyNotFoundException or NullReferenceException or OverflowException)
        {
            return new(VerificationStatus.Invalid, "CHECKPOINT_INVALID", 0, null, null);
        }

        var file = LedgerSnapshot.Take(request.LedgerPath);
        if (file.FailureCode is not null)
        {
            return checkpoint.Sequence < 0 && file.State == LedgerFileState.Absent
                ? new(VerificationStatus.Incomplete, "NOTHING_RECORDED_YET", 0, checkpoint.Sequence, null)
                : new(VerificationStatus.Unavailable, file.State == LedgerFileState.Absent ? "LEDGER_MISSING" : "LEDGER_UNREADABLE", 0, checkpoint.Sequence, null);
        }

        var scan = LedgerScan.Read(file.Bytes);
        OrderLedgerResult Result(VerificationStatus status, string? problem) => new(status, problem, scan.Records.Count, checkpoint.Sequence, scan.Tip?.EntryHash);
        if (!scan.IsClean)
        {
            return Result(VerificationStatus.Invalid, scan.FirstError?.Code ?? "LEDGER_INVALID");
        }

        if (scan.Records.Any(r => r.Text("ledgerId") != checkpoint.LedgerId) || scan.Records.GroupBy(r => r.Text("eventId") ?? string.Empty, StringComparer.Ordinal).Any(g => g.Key.Length == 0 || g.Count() > 1))
        {
            return Result(VerificationStatus.Invalid, "LEDGER_ENTRY_NOT_EXPECTED");
        }

        bool Holds(long sequence, string hash) => sequence < 0 || (sequence < scan.Records.Count && scan.Records[(int)sequence].EntryHash == hash);
        if (!Holds(checkpoint.Sequence, checkpoint.EntryHash))
        {
            return Result(VerificationStatus.CheckpointMismatch, "LEDGER_TRUNCATED_OR_REPLACED");
        }

        if (request.KnownTip is { } known && !Holds(known.Sequence, known.EntryHash))
        {
            return Result(VerificationStatus.CheckpointMismatch, "KNOWN_TIP_NOT_FOUND");
        }

        var beyond = scan.Records.Skip((int)checkpoint.Sequence + 1).ToList();
        if (beyond.Any(r => !checkpoint.Pending.Contains(r.Text("eventId")!, StringComparer.Ordinal)))
        {
            return Result(VerificationStatus.CheckpointMismatch, "LEDGER_UNEXPECTED_ENTRIES");
        }

        // The server is writing now, or stopped while it wrote. It finishes this with its next event.
        return beyond.Count > 0 || checkpoint.Pending.Count > 0 ? Result(VerificationStatus.Incomplete, "WRITE_NOT_FINISHED") : Result(VerificationStatus.Valid, null);
    }

    private static Checkpoint Read(OrderLedgerRequest request)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(request.PublicKeyPath));
        var spki = key.ExportSubjectPublicKeyInfo();
        var bytes = DurableFile.ReadShared(request.CheckpointPath); // does not hinder the server, which replaces this file
        if (!KeyIds.IsP256(spki) || KeyIds.Of(spki) != request.KeyId || bytes.Length > MaxCheckpointBytes)
        {
            throw new CryptographicException("The key or the checkpoint is not the expected one.");
        }

        var map = StrictJson.ParseObject(bytes);
        var signature = Convert.FromBase64String((string)map["signature"]!);
        map.Remove("signature");
        if ((string)map["schema"]! != CheckpointSchema || (string)map["signerKeyId"]! != request.KeyId
            || !key.VerifyData(CanonicalJson.Bytes(map), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation))
        {
            throw new CryptographicException("The checkpoint is not signed by the expected key.");
        }

        return new Checkpoint((string)map["ledgerId"]!, (long)(BigInteger)map["sequence"]!, (string)map["entryHash"]!, ((List<object?>)map["pending"]!).Select(p => (string)p!).ToList());
    }
}
