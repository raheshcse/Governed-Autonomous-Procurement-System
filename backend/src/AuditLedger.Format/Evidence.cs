using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;

namespace AuditLedger.Format;

/// <summary>What a signed statement is for. The purpose is inside the signed bytes, so a checkpoint signature can never pass as an attestation or a human review.</summary>
public static class EvidenceContext
{
    public const string Checkpoint = "vsl-gov/checkpoint/v1";
    public const string Attestation = "vsl-gov/attestation/v1";
    public const string AttestationCheckpoint = "vsl-gov/attestation-checkpoint/v1";
    public const string Registry = "vsl-gov/key-registry/v1";
    public const string IncidentReview = "vsl-gov/incident-review/v1";
}

/// <summary>Key purposes. One key has one purpose.</summary>
public static class KeyPurpose
{
    public const string Checkpoint = "CHECKPOINT";
    public const string WriterAttestation = "WRITER_ATTESTATION";
    public const string IncidentReview = "INCIDENT_REVIEW";

    public static string? ForContext(string context) => context switch
    {
        EvidenceContext.Checkpoint or EvidenceContext.AttestationCheckpoint => Checkpoint,
        EvidenceContext.Attestation => WriterAttestation,
        EvidenceContext.IncidentReview => IncidentReview,
        _ => null,
    };
}

/// <summary>
/// A statement plus an optional signature (Phase 7.3.4 section 12.2). Algorithm: ECDSA P-256 with SHA-256; signature form: IEEE P1363, fixed. The key id, algorithm and
/// form are inside the signed bytes. An envelope without a signature is allowed on disk but is always reported as unsigned.
/// </summary>
public sealed record EvidenceEnvelope(string Context, IReadOnlyDictionary<string, object?> Body, string? KeyId, string? Signature, string? Algorithm = EvidenceEnvelope.Es256, string? SignatureFormat = EvidenceEnvelope.P1363)
{
    public const string Es256 = "ES256";
    public const string P1363 = "IEEE_P1363";
    private const string Version = "1";

    private Dictionary<string, object?> SignedPart() => new(StringComparer.Ordinal)
    {
        ["envelopeVersion"] = Version,
        ["context"] = Context,
        ["body"] = Body,
        ["keyId"] = KeyId,
        ["algorithm"] = KeyId is null ? null : Algorithm,
        ["signatureFormat"] = KeyId is null ? null : SignatureFormat,
    };

    public byte[] SignedBytes() => CanonicalJson.Bytes(SignedPart());

    /// <summary>The reference the next record in the same store uses. It covers the signed bytes, not the signature.</summary>
    public string Digest() => Hashing.Sha256Hex(SignedBytes());

    public string ToLine()
    {
        var all = SignedPart();
        all["signature"] = Signature;
        return CanonicalJson.Text(all);
    }

    public static EvidenceEnvelope Unsigned(string context, IReadOnlyDictionary<string, object?> body) => new(context, body, null, null);

    public static EvidenceEnvelope Parse(ReadOnlySpan<byte> line)
    {
        var map = StrictJson.ParseObject(line);
        string[] keys = ["algorithm", "body", "context", "envelopeVersion", "keyId", "signature", "signatureFormat"];
        if (map.Count != keys.Length || keys.Any(k => !map.ContainsKey(k)) || !Equals(map["envelopeVersion"], Version) || map["context"] is not string context
            || map["body"] is not Dictionary<string, object?> body || new[] { "algorithm", "keyId", "signature", "signatureFormat" }.Any(k => map[k] is not (null or string)))
        {
            throw new StrictFormatException("SIG_METADATA_INVALID");
        }

        var (keyId, signature, algorithm, format) = (map["keyId"] as string, map["signature"] as string, map["algorithm"] as string, map["signatureFormat"] as string);
        if (keyId is null ? signature is not null || algorithm is not null || format is not null : algorithm is null || format is null)
        {
            throw new StrictFormatException("SIG_METADATA_INVALID");
        }

        return new EvidenceEnvelope(context, body, keyId, signature, algorithm, format);
    }

    public bool VerifiesUnder(byte[] subjectPublicKeyInfo)
    {
        if (!KeyIds.IsP256(subjectPublicKeyInfo))
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(subjectPublicKeyInfo, out var read);
            var signature = Convert.FromBase64String(Signature ?? string.Empty);
            return key.KeySize == 256 && read == subjectPublicKeyInfo.Length && signature.Length == 64 && key.VerifyData(SignedBytes(), signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }
}

public static class KeyIds
{
    // The fixed start of every P-256 public key in its normal form: algorithm "EC public key", named curve prime256v1, one uncompressed point follows.
    private static readonly byte[] P256Start = Convert.FromHexString("3059301306072A8648CE3D020106082A8648CE3D03010703420004");

    /// <summary>True only for a public key on the curve P-256 in the one normal spelling. Other 256-bit curves have the same key size, so the size alone proves nothing.</summary>
    public static bool IsP256(byte[] subjectPublicKeyInfo) => subjectPublicKeyInfo is { Length: 91 } && subjectPublicKeyInfo.AsSpan().StartsWith(P256Start);

    /// <summary>SHA-256 of the public key's SubjectPublicKeyInfo bytes.</summary>
    public static string Of(byte[] subjectPublicKeyInfo) => Hashing.Sha256Hex(subjectPublicKeyInfo);
}

public enum KeyState
{
    Active,
    Retired,
    Revoked,
    Compromised,
}

public sealed record RegisteredKey(
    string KeyId, string Purpose, byte[] PublicKey, string OwnerRole, string IdentityLabel, string LedgerId,
    DateTimeOffset NotBefore, DateTimeOffset NotAfter, KeyState State, DateTimeOffset? StateSince, DateTimeOffset? CompromiseWindowStart, string? Reason)
{
    public IReadOnlyDictionary<string, object?> ToBody() => new Dictionary<string, object?>(StringComparer.Ordinal)
    {
        ["keyId"] = KeyId,
        ["purpose"] = Purpose,
        ["algorithm"] = EvidenceEnvelope.Es256,
        ["signatureFormat"] = EvidenceEnvelope.P1363,
        ["publicKey"] = Convert.ToBase64String(PublicKey),
        ["ownerRole"] = OwnerRole,
        ["identityLabel"] = IdentityLabel,
        ["ledgerId"] = LedgerId,
        ["notBefore"] = Times.Text(NotBefore),
        ["notAfter"] = Times.Text(NotAfter),
        ["state"] = State.ToString(),
        ["stateSince"] = StateSince is { } s ? Times.Text(s) : null,
        ["compromiseWindowStart"] = CompromiseWindowStart is { } c ? Times.Text(c) : null,
        ["reason"] = Reason,
    };

    public static RegisteredKey FromBody(object? value)
    {
        if (value is not Dictionary<string, object?> b || b.Count != 14)
        {
            throw new StrictFormatException("KEY_UNTRUSTED");
        }

        try
        {
            var spki = Convert.FromBase64String((string)b["publicKey"]!);
            var key = new RegisteredKey((string)b["keyId"]!, (string)b["purpose"]!, spki, (string)b["ownerRole"]!, (string)b["identityLabel"]!, (string)b["ledgerId"]!,
                Times.Parse((string)b["notBefore"]!), Times.Parse((string)b["notAfter"]!), Enum.Parse<KeyState>((string)b["state"]!),
                b["stateSince"] is string s ? Times.Parse(s) : null, b["compromiseWindowStart"] is string c ? Times.Parse(c) : null, b["reason"] as string);
            using (var check = ECDsa.Create())
            {
                check.ImportSubjectPublicKeyInfo(spki, out var read);
                if (!KeyIds.IsP256(spki) || read != spki.Length || !check.ExportSubjectPublicKeyInfo().AsSpan().SequenceEqual(spki))
                {
                    throw new StrictFormatException("KEY_UNTRUSTED"); // only the one normal spelling of a key, so its id is unique
                }
            }

            if (key.KeyId != KeyIds.Of(spki) || !Equals(b["algorithm"], EvidenceEnvelope.Es256) || !Equals(b["signatureFormat"], EvidenceEnvelope.P1363) || !Enum.IsDefined(key.State))
            {
                throw new StrictFormatException("KEY_UNTRUSTED");
            }

            return key;
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or KeyNotFoundException or ArgumentException or NullReferenceException or CryptographicException)
        {
            throw new StrictFormatException("KEY_UNTRUSTED");
        }
    }
}

public static class Times
{
    private const string Format = "yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'";

    public static string Text(DateTimeOffset t) => t.ToUniversalTime().ToString(Format, CultureInfo.InvariantCulture);

    public static DateTimeOffset Parse(string s) => DateTimeOffset.ParseExact(s, Format, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);

    public static DateTimeOffset FromLedger(double unixSeconds) => DateTimeOffset.UnixEpoch.AddTicks((long)(unixSeconds * TimeSpan.TicksPerSecond));
}

/// <summary>
/// The list of public keys and what each may do. Every version is a full list signed by the ROOT key and linked to the version before it. The reader pins the root's key id,
/// which must reach it by another way (configuration). Any doubt gives an untrusted registry, never a partly trusted one.
/// </summary>
public sealed class KeyRegistry
{
    private readonly Dictionary<string, RegisteredKey> _keys;

    private KeyRegistry(int version, string digest, DateTimeOffset issuedAt, IEnumerable<RegisteredKey> keys)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(version);
        Version = version;
        Digest = digest;
        IssuedAt = issuedAt;
        _keys = keys.ToDictionary(k => k.KeyId, StringComparer.Ordinal); // the key id is the hash of the public key, so one key cannot be listed twice
    }

    public int Version { get; }

    public string Digest { get; }

    public DateTimeOffset IssuedAt { get; }

    private readonly List<string> _digests = [];

    /// <summary>The digest of one version (1 = the first), or null when this list has no such version.</summary>
    public string? DigestOf(int version) => version >= 1 && version <= _digests.Count ? _digests[version - 1] : null;

    public IReadOnlyCollection<RegisteredKey> Keys => _keys.Values;

    public RegisteredKey? Find(string? keyId) => keyId is null ? null : _keys.GetValueOrDefault(keyId);

    public static Dictionary<string, object?> Body(int version, string? previousDigest, DateTimeOffset issuedAt, byte[] rootPublicKey, IEnumerable<RegisteredKey> keys) => new(StringComparer.Ordinal)
    {
        ["version"] = (long)version,
        ["previousDigest"] = previousDigest,
        ["issuedAt"] = Times.Text(issuedAt),
        ["rootPublicKey"] = Convert.ToBase64String(rootPublicKey),
        ["keys"] = keys.OrderBy(k => k.KeyId, StringComparer.Ordinal).Select(object? (k) => k.ToBody()).ToList(),
    };

    /// <summary>Reads and checks every version. Throws <see cref="StrictFormatException"/> with KEY_UNTRUSTED when the chain does not reach the pinned root or history was changed.</summary>
    /// <param name="minimumVersion">The newest version the caller already knows of. An older list may hide a withdrawn key, so it is refused.</param>
    /// <param name="maximumAge">How old the newest version may be. Null = not checked here.</param>
    public static KeyRegistry Load(string path, string pinnedRootKeyId, int minimumVersion = 0, TimeSpan? maximumAge = null, DateTimeOffset? now = null)
    {
        var registry = FromEnvelopes(EvidenceStore.ReadAll(path), pinnedRootKeyId);
        return registry.Version < minimumVersion ? throw new StrictFormatException("KEY_REGISTRY_ROLLBACK")
            : maximumAge is { } age && (now ?? DateTimeOffset.UtcNow) - registry.IssuedAt > age ? throw new StrictFormatException("KEY_TRUST_STALE")
            : registry;
    }

    public static KeyRegistry FromEnvelopes(IReadOnlyList<EvidenceEnvelope> versions, string pinnedRootKeyId)
    {
        static StrictFormatException Untrusted() => new("KEY_UNTRUSTED");
        KeyRegistry? current = null;
        foreach (var e in versions)
        {
            try
            {
                var spki = Convert.FromBase64String((string)e.Body["rootPublicKey"]!);
                if (e.Context != EvidenceContext.Registry || e.KeyId != pinnedRootKeyId || KeyIds.Of(spki) != pinnedRootKeyId || e.Algorithm != EvidenceEnvelope.Es256
                    || e.SignatureFormat != EvidenceEnvelope.P1363 || !e.VerifiesUnder(spki))
                {
                    throw Untrusted();
                }

                var next = new KeyRegistry((int)(BigInteger)e.Body["version"]!, e.Digest(), Times.Parse((string)e.Body["issuedAt"]!), ((List<object?>)e.Body["keys"]!).Select(RegisteredKey.FromBody));
                if (next.Version != (current?.Version ?? 0) + 1 || (e.Body["previousDigest"] as string) != current?.Digest || next.IssuedAt < current?.IssuedAt || (current is not null && !next.Continues(current)))
                {
                    throw Untrusted();
                }

                next._digests.AddRange(current?._digests ?? []);
                next._digests.Add(next.Digest);
                current = next;
            }
            catch (Exception ex) when (ex is FormatException or InvalidCastException or KeyNotFoundException or ArgumentException or OverflowException or NullReferenceException)
            {
                throw Untrusted();
            }
        }

        return current ?? throw Untrusted();
    }

    /// <summary>A key is never removed, never changed, and never goes back to Active; a compromise window never moves later.</summary>
    private bool Continues(KeyRegistry before) => before.Keys.All(old =>
        Find(old.KeyId) is { } now
        && now.Purpose == old.Purpose && now.PublicKey.AsSpan().SequenceEqual(old.PublicKey) && now.IdentityLabel == old.IdentityLabel && now.LedgerId == old.LedgerId
        && now.NotBefore == old.NotBefore && now.NotAfter == old.NotAfter && now.State >= old.State
        && (old.State == KeyState.Active || now.StateSince <= old.StateSince) // moving it later would make bad signatures good again
        && (old.CompromiseWindowStart is null || now.CompromiseWindowStart <= old.CompromiseWindowStart));

    /// <summary>
    /// Judges a signed statement. <paramref name="claimedTime"/> is the best time evidence there is, and in this project that is only a time the custodian wrote down, so a good
    /// result is "limited", never fully verified. Without any time evidence the key is judged as of <paramref name="now"/>. Returns a code: SIG_VALID_LIMITED, or the reason it is not acceptable.
    /// </summary>
    public string Judge(EvidenceEnvelope envelope, string expectedContext, string ledgerId, DateTimeOffset? claimedTime, DateTimeOffset now)
    {
        if (envelope.Context != expectedContext || !Equals(envelope.Body.GetValueOrDefault("ledgerId"), ledgerId))
        {
            return "SIG_CONTEXT_MISMATCH";
        }

        if (envelope.KeyId is null || envelope.Signature is null)
        {
            return "SIG_MISSING";
        }

        if (Find(envelope.KeyId) is not { } key)
        {
            return "SIG_KEY_UNKNOWN";
        }

        if (envelope.Algorithm != EvidenceEnvelope.Es256)
        {
            return "SIG_ALG_UNSUPPORTED";
        }

        if (envelope.SignatureFormat != EvidenceEnvelope.P1363)
        {
            return "SIG_FORMAT_MISMATCH";
        }

        if (!envelope.VerifiesUnder(key.PublicKey))
        {
            return "SIG_INVALID";
        }

        // A human reviewer may be registered for every ledger ("*"). A machine key is always for exactly one ledger.
        var scope = key.LedgerId == ledgerId || (key.Purpose == KeyPurpose.IncidentReview && key.LedgerId == "*");
        if (key.Purpose != KeyPurpose.ForContext(expectedContext) || !scope)
        {
            return "SIG_SIGNER_NOT_AUTHORISED";
        }

        return key.State switch
        {
            KeyState.Compromised => "SIG_KEY_REVOKED_NO_ANCHOR", // a time the custodian wrote is not proof against a stolen key
            _ when claimedTime < key.NotBefore => "SIG_KEY_NOT_YET_VALID",
            KeyState.Revoked when key.Purpose == KeyPurpose.IncidentReview => "SIG_KEY_REVOKED_NO_ANCHOR", // a withdrawn reviewer could type in an old date
            KeyState.Revoked when key.Purpose == KeyPurpose.Checkpoint => "SIG_KEY_REVOKED_NO_ANCHOR", // this key writes the times itself, so its own word cannot date it. For a normal change of keys use Retired
            _ when claimedTime is null => key.State != KeyState.Active ? "SIG_KEY_REVOKED_NO_ANCHOR" : now > key.NotAfter ? "SIG_KEY_EXPIRED" : now < key.NotBefore ? "SIG_KEY_NOT_YET_VALID" : "SIG_VALID_LIMITED",
            _ when claimedTime > key.NotAfter => "SIG_KEY_EXPIRED",
            KeyState.Active => "SIG_VALID_LIMITED",
            _ => claimedTime < key.StateSince ? "SIG_VALID_LIMITED" : "SIG_KEY_REVOKED_NO_ANCHOR",
        };
    }
}

/// <summary>The piece of a half-written line that was set aside, and where it is kept.</summary>
public sealed record TornLine(string KeptAt, string Sha256, int Length);

/// <summary>Append-only files of envelopes, one per line. Used for checkpoints, attestations, the key registry and incidents.</summary>
public static class EvidenceStore
{
    /// <summary>
    /// A crash can leave half of the last line. Such a line was never confirmed to anybody, because an append only returns after the whole line is on the disk. This keeps the
    /// piece in a new file beside the store and then shortens the store to its complete lines. It must be asked for by a person; nothing calls it automatically.
    /// Refused when there is no complete line at all, when the last line is complete, when only its line end is missing, when any complete line cannot be read, or when
    /// <paramref name="sound"/> says that the rest is not what it should be.
    /// </summary>
    /// <param name="beforeCut">Runs after the piece is safely kept and before the file is shortened. If it throws, the file is not changed.</param>
    public static TornLine SetAsideTornLine(string path, TimeSpan gateLimit, DateTimeOffset now, Func<IReadOnlyList<EvidenceEnvelope>, bool> sound, Action<TornLine>? beforeCut = null)
    {
        using var gate = DurableFile.TakeGate(path + ".gate", gateLimit) ?? throw new TimeoutException("The evidence store is busy.");
        var bytes = DurableFile.ReadShared(path);
        var complete = Array.LastIndexOf(bytes, (byte)'\n') + 1;
        if (complete == bytes.Length)
        {
            throw new StrictFormatException("EVD_NO_TORN_LINE");
        }

        if (complete == 0 || !sound(Parse(bytes[..complete])))
        {
            throw new StrictFormatException("EVD_STORE_NOT_SOUND");
        }

        var piece = bytes[complete..];
        if (Enumerable.Range(0, piece.Length).Any(i => piece[i] == (byte)'}' && IsWholeEnvelope(piece[..(i + 1)])))
        {
            throw new StrictFormatException("EVD_LAST_LINE_IS_WHOLE"); // only the line end is missing or wrong, whatever stands after the statement: the statement itself is there and may have been confirmed, so it is never removed
        }

        var kept = $"{path}.torn-{now.UtcDateTime:yyyyMMdd'T'HHmmss}-{Guid.NewGuid():N}";
        using (var copy = new FileStream(kept, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            copy.Write(piece);
            copy.Flush(flushToDisk: true);
        }

        var torn = new TornLine(kept, Hashing.Sha256Hex(piece), piece.Length);
        beforeCut?.Invoke(torn);
        using (var store = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.Read))
        {
            store.SetLength(complete);
            store.Flush(flushToDisk: true);
        }

        return torn;
    }

    private static bool IsWholeEnvelope(byte[] piece)
    {
        try
        {
            _ = EvidenceEnvelope.Parse(piece);
            return true;
        }
        catch (StrictFormatException)
        {
            return false;
        }
    }


    public static IReadOnlyList<EvidenceEnvelope> ReadAll(string path) => Parse(DurableFile.ReadShared(path));

    public static IReadOnlyList<EvidenceEnvelope> Parse(byte[] bytes)
    {
        var list = new List<EvidenceEnvelope>();
        if (bytes.Length == 0)
        {
            return list;
        }

        if (bytes[^1] != (byte)'\n')
        {
            throw new StrictFormatException("SIG_METADATA_INVALID");
        }

        var start = 0;
        while (start < bytes.Length)
        {
            var end = Array.IndexOf(bytes, (byte)'\n', start);
            list.Add(EvidenceEnvelope.Parse(bytes.AsSpan(start, end - start)));
            start = end + 1;
        }

        return list;
    }

    /// <summary>
    /// Adds one record under an exclusive gate. <paramref name="build"/> gets every stored record, already read again inside the gate, so the previous-reference link cannot race.
    /// Refuses when the existing file cannot be read strictly: a damaged store is never extended or repaired. Returns null when the builder decides there is nothing to add.
    /// </summary>
    public static EvidenceEnvelope? Append(string path, TimeSpan gateLimit, Func<IReadOnlyList<EvidenceEnvelope>, EvidenceEnvelope?> build)
    {
        using var gate = DurableFile.TakeGate(path + ".gate", gateLimit) ?? throw new TimeoutException("The evidence store is busy.");
        var existing = File.Exists(path) ? ReadAll(path) : [];
        var next = build(existing);
        if (next is not null)
        {
            DurableFile.AppendLine(path, next.ToLine());
        }

        return next;
    }
}

public static class DurableFile
{
    /// <summary>True when two paths are the same place as far as their text shows. Links and short names are not resolved.</summary>
    public static bool SamePath(string a, string b) => string.Equals(
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(a)), Path.TrimEndingDirectorySeparator(Path.GetFullPath(b)), OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    /// <summary>
    /// True when two paths lead to the same place, also through links and junctions. For rules that say "these must be DIFFERENT folders". A path part that cannot be looked up is
    /// compared by its text. Windows short names, "subst" drives and network names for a local folder are still not seen.
    /// </summary>
    public static bool SamePlace(string a, string b) => SamePath(a, b) || SamePath(Resolve(a, 0), Resolve(b, 0));

    /// <summary>True when a file, or the file its link leads to, lies in this folder.</summary>
    public static bool LiesIn(string file, string folder) =>
        SamePlace(Path.GetDirectoryName(Path.GetFullPath(file))!, folder) || SamePlace(Path.GetDirectoryName(Resolve(file, 0))!, folder);

    private static string Resolve(string path, int depth)
    {
        path = Path.GetFullPath(path);
        var current = Path.GetPathRoot(path)!;
        foreach (var part in path[current.Length..].Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            string? target = null;
            try
            {
                target = depth < 40 ? new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: false)?.FullName : null;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Not there yet, or not allowed to look.
            }

            if (target is not null)
            {
                current = Resolve(target, depth + 1); // the target can itself be reached through links
            }
        }

        return current;
    }

    public static byte[] ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length];
        stream.ReadExactly(bytes);
        return bytes;
    }

    /// <summary>An exclusive cross-process gate: a file opened with no sharing. The operating system releases it if the holder dies. Null when the time is up.</summary>
    public static IDisposable? TakeGate(string path, TimeSpan limit)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try
            {
                return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (Directory.Exists(Path.GetDirectoryName(path)))
            {
                if (clock.Elapsed >= limit)
                {
                    return null;
                }

                Thread.Sleep(10);
            }
        }
    }

    public static void AppendLine(string path, string line)
    {
        using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.Read);
        stream.Write(System.Text.Encoding.ASCII.GetBytes(line + "\n"));
        stream.Flush(flushToDisk: true);
    }

    /// <summary>Writes a whole small file safely: a temporary file first, flushed, then moved into place.</summary>
    public static void Replace(string path, byte[] content)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            stream.Write(content);
            stream.Flush(flushToDisk: true);
        }

        File.Move(temporary, path, overwrite: true);
    }
}
