using System.Globalization;
using System.Security.Cryptography;
using AuditLedger.Custodian;
using AuditLedger.Format;
using AuditLedger.Signing;

const string usage = """
    AuditLedger.Custodian: keeps checkpoints, attestations and the public-key registry. It never writes the ledger. Development keys only.
    A passphrase is read from the environment variable you name, never from the command line.
      new-key              --out FILE --passphrase-env NAME
      register-key         --registry FILE --root-key FILE --passphrase-env NAME --public FILE.pub --purpose CHECKPOINT|WRITER_ATTESTATION|INCIDENT_REVIEW
                           --label LABEL --owner-role ROLE --ledger-id ID --valid-days N
      change-key           --registry FILE --root-key FILE --passphrase-env NAME --key-id ID --state Retired|Revoked|Compromised --reason CODE [--window-start UTC]
      checkpoint           --ledger-id ID --ledger FILE --checkpoints FILE --label LABEL [--key FILE --passphrase-env NAME --registry FILE --root KEYID]
      attest               --ledger-id ID --ledger FILE --attestations FILE --register-export FILE --label WRITERLABEL --key FILE --passphrase-env NAME --registry FILE --root KEYID
      checkpoint-attestations --ledger-id ID --attestations FILE --anchors FILE --label LABEL --key FILE --passphrase-env NAME --registry FILE --root KEYID
    """;
var service = new CustodianService();
var o = new Dictionary<string, string>(StringComparer.Ordinal);
string Need(string name) => o.GetValueOrDefault(name) ?? throw new ArgumentException("Missing " + name);
string Passphrase() => Environment.GetEnvironmentVariable(Need("--passphrase-env")) ?? throw new ArgumentException("The passphrase environment variable is not set.");
KeyRegistry Registry() => KeyRegistry.Load(Need("--registry"), Need("--root"));
try
{
    if (args.Length == 0 || args.Length % 2 == 0)
    {
        Console.Error.WriteLine(usage);
        return 2;
    }

    for (var i = 1; i < args.Length; i += 2)
    {
        o[args[i]] = args[i + 1];
    }

    switch (args[0])
    {
        case "new-key":
            using (var created = EvidenceSigner.Create(Need("--out"), Passphrase()))
            {
                Console.WriteLine("Key id: " + created.KeyId);
            }

            return 0;
        case "register-key":
            using (var root = EvidenceSigner.Load(Need("--root-key"), Passphrase()))
            {
                var spki = EvidenceSigner.ReadPublicKey(Need("--public"));
                var now = DateTimeOffset.UtcNow;
                var added = new RegisteredKey(KeyIds.Of(spki), Need("--purpose"), spki, Need("--owner-role"), Need("--label"), Need("--ledger-id"), now,
                    now.AddDays(int.Parse(Need("--valid-days"), CultureInfo.InvariantCulture)), KeyState.Active, null, null, null);
                var registry = service.ChangeRegistry(Need("--registry"), root, keys => keys.Any(k => k.KeyId == added.KeyId) ? throw new CustodianException("KEY_ALREADY_REGISTERED") : [.. keys, added]);
                Console.WriteLine($"Registry version {registry.Version}. Key {added.KeyId} registered. Root key id to pin: {root.KeyId}");
            }

            return 0;
        case "change-key":
            using (var root = EvidenceSigner.Load(Need("--root-key"), Passphrase()))
            {
                var id = Need("--key-id");
                var state = Enum.Parse<KeyState>(Need("--state"));
                DateTimeOffset? window = o.TryGetValue("--window-start", out var w) ? DateTimeOffset.Parse(w, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal) : null;
                var registry = service.ChangeRegistry(Need("--registry"), root, keys => keys.Any(k => k.KeyId == id)
                    ? keys.Select(k => k.KeyId == id ? k with { State = state, StateSince = k.StateSince ?? DateTimeOffset.UtcNow, CompromiseWindowStart = window ?? k.CompromiseWindowStart, Reason = Need("--reason") } : k)
                    : throw new CustodianException("SIG_KEY_UNKNOWN"));
                Console.WriteLine($"Registry version {registry.Version}. Key {id} is now {state}. Give operators and the verifier this version number: older lists must be refused.");
            }

            return 0;
        case "checkpoint":
            using (var signer = o.TryGetValue("--key", out var file) ? EvidenceSigner.Load(file, Passphrase()) : null)
            {
                var c = service.Checkpoint(Need("--ledger-id"), Need("--ledger"), Need("--checkpoints"), Need("--label"), signer, signer is null ? null : Registry());
                Console.WriteLine(c is null ? "The ledger has not moved. No checkpoint was added." : $"Checkpoint {c.Digest()} at sequence {LedgerCheckpointRecord.From(c).Sequence}{(signer is null ? " (UNSIGNED)" : string.Empty)}.");
            }

            return 0;
        case "attest":
            using (var signer = EvidenceSigner.Load(Need("--key"), Passphrase()))
            {
                var count = service.Attest(Need("--ledger-id"), Need("--ledger"), Need("--attestations"), RegisterExport.Parse(DurableFile.ReadShared(Need("--register-export"))), Need("--label"), signer, Registry());
                Console.WriteLine($"{count} attestation(s) added.");
            }

            return 0;
        case "checkpoint-attestations":
            using (var signer = EvidenceSigner.Load(Need("--key"), Passphrase()))
            {
                var c = service.CheckpointAttestations(Need("--ledger-id"), Need("--attestations"), Need("--anchors"), Need("--label"), signer, Registry());
                Console.WriteLine(c is null ? "Nothing new to witness." : "Attestation store witnessed.");
            }

            return 0;
        default:
            Console.Error.WriteLine(usage);
            return 2;
    }
}
catch (ArgumentException ex)
{
    Console.Error.WriteLine(ex.Message);
    return 2;
}
catch (Exception ex) when (ex is CustodianException or StrictFormatException)
{
    Console.Error.WriteLine("Refused: " + ex.Message);
    return 30;
}
catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or TimeoutException)
{
    Console.Error.WriteLine($"Failed ({ex.GetType().Name}). Nothing was signed or stored by this command.");
    return 31;
}
