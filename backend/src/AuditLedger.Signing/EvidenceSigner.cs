using System.Security.Cryptography;
using System.Text;
using AuditLedger.Format;

namespace AuditLedger.Signing;

/// <summary>
/// A software signing key kept in an encrypted file. Suitable for development only: a real deployment needs a key service or HSM with a key that cannot be exported.
/// The key is never written unencrypted, never logged and never put in a result.
/// </summary>
public sealed class EvidenceSigner : IDisposable
{
    private const int MinimumPassphrase = 12;
    private static readonly PbeParameters Protection = new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000);
    private readonly ECDsa _key;

    private EvidenceSigner(ECDsa key)
    {
        _key = key;
        PublicKey = key.ExportSubjectPublicKeyInfo();
        KeyId = KeyIds.Of(PublicKey);
    }

    public string KeyId { get; }

    public byte[] PublicKey { get; }

    /// <summary>Makes a new P-256 key and writes it encrypted. Refuses to replace a file. The public half goes to the same name plus ".pub".</summary>
    public static EvidenceSigner Create(string path, string passphrase)
    {
        if (passphrase is null || passphrase.Length < MinimumPassphrase)
        {
            throw new ArgumentException($"The passphrase needs at least {MinimumPassphrase} characters.");
        }

        var signer = new EvidenceSigner(ECDsa.Create(ECCurve.NamedCurves.nistP256));
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
        if (!OperatingSystem.IsWindows())
        {
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        }

        using (var stream = new FileStream(path, options))
        {
            stream.Write(Encoding.ASCII.GetBytes(signer._key.ExportEncryptedPkcs8PrivateKeyPem(passphrase, Protection)));
        }

        File.WriteAllText(path + ".pub", signer._key.ExportSubjectPublicKeyInfoPem());
        return signer;
    }

    public static EvidenceSigner Load(string path, string passphrase)
    {
        var pem = File.ReadAllText(path);
        if (!pem.Contains("ENCRYPTED PRIVATE KEY", StringComparison.Ordinal))
        {
            throw new CryptographicException("The key file is not encrypted, so it is refused.");
        }

        var key = ECDsa.Create();
        key.ImportFromEncryptedPem(pem, passphrase);
        if (!KeyIds.IsP256(key.ExportSubjectPublicKeyInfo()))
        {
            key.Dispose();
            throw new CryptographicException("Only P-256 keys are used.");
        }

        return new EvidenceSigner(key);
    }

    public static byte[] ReadPublicKey(string path)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(File.ReadAllText(path));
        return key.ExportSubjectPublicKeyInfo();
    }

    /// <summary>Signs, then checks its own signature before giving it back.</summary>
    public EvidenceEnvelope Sign(string context, IReadOnlyDictionary<string, object?> body)
    {
        var envelope = new EvidenceEnvelope(context, body, KeyId, null);
        envelope = envelope with { Signature = Convert.ToBase64String(_key.SignData(envelope.SignedBytes(), HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation)) };
        envelope = EvidenceEnvelope.Parse(Encoding.ASCII.GetBytes(envelope.ToLine())); // exactly what a reader will get from the file, so the check below is about the stored form
        return envelope.VerifiesUnder(PublicKey) ? envelope : throw new CryptographicException("The new signature did not verify, so it is not used.");
    }

    public void Dispose() => _key.Dispose();
}
