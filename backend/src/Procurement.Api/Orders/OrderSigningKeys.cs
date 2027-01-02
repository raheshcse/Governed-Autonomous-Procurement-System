using System.Security.Cryptography;
using AuditLedger.Format;
using Microsoft.AspNetCore.DataProtection;
using Procurement.AuditLedgerWriter;

namespace Procurement.Api.Orders;

/// <summary>
/// The server's ECDSA P-256 key for approval decisions and order ledger checkpoints. It is made on first use. The private key is stored only encrypted by ASP.NET Data
/// Protection (the same protection as the session cookies), never in plain text and never in the database. Public keys are stored beside it, so that a signature can be
/// checked without the private key.
///
/// What a signature proves: this server, holding this key, recorded this decision after signing the approver in. It is not the approver's own personal signature, and
/// whoever controls both the server account and the key folder could sign something else.
/// </summary>
public sealed class OrderSigningKeys : IOrderSigner, IDisposable
{
    private const string Purpose = "Procurement.Orders.Signing.v1";
    private const string PrivateFile = "signing.key";

    private readonly string _folder;
    private readonly IDataProtector _protector;
    private readonly object _lock = new();
    private ECDsa? _key;
    private string? _keyId;

    public OrderSigningKeys(OrderSettings settings, IDataProtectionProvider protection)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(protection);
        _folder = settings.KeyFolder;
        _protector = protection.CreateProtector(Purpose);
    }

    public string KeyId
    {
        get
        {
            Load();
            return _keyId!;
        }
    }

    public byte[] Sign(byte[] data)
    {
        ArgumentNullException.ThrowIfNull(data);
        lock (_lock)
        {
            Load();
            return _key!.SignData(data, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
    }

    public bool Verify(string keyId, byte[] data, byte[] signature)
    {
        // The id is the hash of the public key, so it also has to match the content of the file it names.
        if (!Hashing.IsHash(keyId) || data is null || signature is null)
        {
            return false;
        }

        try
        {
            using var key = ECDsa.Create();
            key.ImportFromPem(File.ReadAllText(Path.Combine(_folder, keyId + ".pub.pem")));
            var spki = key.ExportSubjectPublicKeyInfo();
            return KeyIds.IsP256(spki) && KeyIds.Of(spki) == keyId && key.VerifyData(data, signature, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or ArgumentException)
        {
            return false;
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _key?.Dispose();
            _key = null;
        }
    }

    /// <summary>Loads the key, or makes it if there is none. A key file that cannot be read or decrypted is never replaced: signing stops instead.</summary>
    private void Load()
    {
        lock (_lock)
        {
            if (_key is not null)
            {
                return;
            }

            if (OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(_folder);
            }
            else
            {
                Directory.CreateDirectory(_folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }

            var path = Path.Combine(_folder, PrivateFile);
            var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            try
            {
                if (!File.Exists(path))
                {
                    var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
                    if (!OperatingSystem.IsWindows())
                    {
                        options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                    }

                    try
                    {
                        using var stream = new FileStream(path, options);
                        stream.Write(_protector.Protect(key.ExportPkcs8PrivateKey()));
                        stream.Flush(flushToDisk: true);
                    }
                    catch (IOException) when (File.Exists(path))
                    {
                        // Another instance made it a moment ago; its key is the one that is read below.
                    }
                }

                key.ImportPkcs8PrivateKey(_protector.Unprotect(File.ReadAllBytes(path)), out _);
                var spki = key.ExportSubjectPublicKeyInfo();
                var id = KeyIds.Of(spki);
                var publicPath = Path.Combine(_folder, id + ".pub.pem");
                if (!File.Exists(publicPath))
                {
                    File.WriteAllText(publicPath, key.ExportSubjectPublicKeyInfoPem());
                }

                (_key, _keyId) = (key, id);
            }
            catch
            {
                key.Dispose();
                throw;
            }
        }
    }
}
