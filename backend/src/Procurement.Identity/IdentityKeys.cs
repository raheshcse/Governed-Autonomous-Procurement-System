using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.AspNetCore.DataProtection.Repositories;
using Microsoft.AspNetCore.DataProtection.XmlEncryption;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;

namespace Procurement.Identity;

/// <summary>
/// The Data Protection keys. They protect the authenticator secrets, the cookies and the CSRF tokens. They are kept in a folder of their own, never beside the database and never in
/// the source tree, and they are encrypted:
/// with a certificate when one is named (can be moved to another computer or service account together with the folder), otherwise on Windows with DPAPI for the account that runs the
/// API (cannot be moved: after a move the second factors are set up again). On other systems without a certificate the key files are NOT encrypted, only the folder is private.
/// </summary>
public static class IdentityKeys
{
    public const string FolderSetting = "Identity:KeyFolder";
    public const string CertificateSetting = "Identity:KeyCertificateThumbprint";

    public static string Folder(IConfiguration? configuration)
    {
        if (configuration?[FolderSetting] is { } named && !string.IsNullOrWhiteSpace(named))
        {
            return Path.GetFullPath(named);
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify);
        return string.IsNullOrWhiteSpace(home)
            ? throw new InvalidOperationException($"This account has no profile folder. Set {FolderSetting}.") // better than keys that are gone after a restart
            : Path.Combine(home, "GovernedProcurement", "identity-keys");
    }

    internal static void Configure(KeyManagementOptions options, IConfiguration? configuration, ILoggerFactory logging)
    {
        var folder = Folder(configuration);
        if (OperatingSystem.IsWindows())
        {
            Directory.CreateDirectory(folder);
        }
        else
        {
            Directory.CreateDirectory(folder, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        options.XmlRepository = new FileSystemXmlRepository(new DirectoryInfo(folder), logging);
        if (configuration?[CertificateSetting] is { } thumbprint && !string.IsNullOrWhiteSpace(thumbprint))
        {
            options.XmlEncryptor = new CertificateXmlEncryptor(Certificate(thumbprint), logging);
        }
        else if (OperatingSystem.IsWindows())
        {
            options.XmlEncryptor = new DpapiXmlEncryptor(protectToLocalMachine: false, logging);
        }
    }

    private static X509Certificate2 Certificate(string thumbprint)
    {
        var wanted = new string(thumbprint.Where(char.IsAsciiHexDigit).ToArray());
        foreach (var location in new[] { StoreLocation.CurrentUser, StoreLocation.LocalMachine })
        {
            try
            {
                using var store = new X509Store(StoreName.My, location);
                store.Open(OpenFlags.ReadOnly);
                if (store.Certificates.Find(X509FindType.FindByThumbprint, wanted, validOnly: false).FirstOrDefault(c => c.HasPrivateKey) is { } found)
                {
                    return found;
                }
            }
            catch (CryptographicException)
            {
                // Not every system has both stores.
            }
        }

        throw new InvalidOperationException($"The certificate named in {CertificateSetting}, with its private key, is not in this account's or the computer's personal store.");
    }
}
