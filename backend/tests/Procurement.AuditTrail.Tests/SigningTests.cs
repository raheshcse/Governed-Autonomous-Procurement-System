using System.Security.Cryptography;
using System.Text;
using AuditLedger.Custodian;
using AuditLedger.Format;
using AuditLedger.Signing;
using AuditLedger.Verifier;
using Procurement.AuditLedgerWriter;

namespace Procurement.AuditTrail.Tests;

/// <summary>Phase 6: signatures, the key registry, and what may and may not be said about who wrote the evidence. Development keys only.</summary>
public class SigningTests
{
    private static async Task<TrailWorld> SignedWorldAsync(int decisions = 2)
    {
        var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(decisions);
        await w.WitnessAsync();
        await w.ExportAsync();
        return w;
    }

    private static void AssertCode(VerificationReport r, string code) => Assert.True(r.Findings.Any(f => f.Code == code), "Found only: " + string.Join(",", r.Findings.Select(f => f.Code)));

    [Fact]
    public async Task Correct_signatures_give_AUTH_PARTIAL_and_never_a_full_claim()
    {
        await using var w = await SignedWorldAsync();

        var r = w.Verify(VerificationProfile.Full, authenticity: true);

        Assert.True(r.Overall == VerificationStatus.Valid, string.Join(",", r.Findings.Select(f => f.Code)));
        Assert.Equal(AuthenticityStatus.Partial, r.Authenticity); // every time stamp is the custodian's own word, so "verified" would be too much
        AssertCode(r, "ANCHOR_CUSTODIAN_TIME_ONLY");
        Assert.Equal("CHECKED", r.Coverage[Property.Authenticity]);
    }

    [Theory]
    [InlineData("payload changed", "SIG_INVALID", "AUTH_FAILED")]
    [InlineData("signature changed", "SIG_INVALID", "AUTH_FAILED")]
    [InlineData("signature removed", "SIG_MISSING", "AUTH_UNVERIFIABLE")]
    [InlineData("other key id", "SIG_KEY_UNKNOWN", "AUTH_UNVERIFIABLE")]
    [InlineData("other algorithm", "SIG_ALG_UNSUPPORTED", "AUTH_UNVERIFIABLE")]
    [InlineData("other format", "SIG_FORMAT_MISMATCH", "AUTH_FAILED")]
    [InlineData("signed by an unregistered key", "SIG_KEY_UNKNOWN", "AUTH_UNVERIFIABLE")]
    [InlineData("signed by the writer key", "SIG_SIGNER_NOT_AUTHORISED", "AUTH_FAILED")]
    [InlineData("signed for another purpose", "SIG_CONTEXT_MISMATCH", "AUTH_FAILED")]
    [InlineData("another custodian name", "SIG_SIGNER_NOT_AUTHORISED", "AUTH_FAILED")]
    public async Task A_checkpoint_that_is_not_signed_correctly_is_never_treated_as_authentic(string kind, string code, string authenticity)
    {
        await using var w = await SignedWorldAsync(1);
        var good = EvidenceStore.ReadAll(w.CheckpointsPath)[0];
        var body = LedgerCheckpointRecord.From(good);
        var bad = kind switch
        {
            "payload changed" => good with { Body = (body with { CheckpointRecordedAt = body.CheckpointRecordedAt.AddSeconds(1) }).ToBody() },
            "signature changed" => good with { Signature = Convert.ToBase64String(new byte[64]) },
            "signature removed" => EvidenceEnvelope.Unsigned(good.Context, good.Body),
            "other key id" => good with { KeyId = new string('a', 64) },
            "other algorithm" => good with { Algorithm = "none" },
            "other format" => good with { SignatureFormat = "DER" },
            "signed by an unregistered key" => w.Key("stranger").Sign(EvidenceContext.Checkpoint, body.ToBody()),
            "signed by the writer key" => w.Key("writer").Sign(EvidenceContext.Checkpoint, body.ToBody()),
            "signed for another purpose" => w.Key("checkpoint").Sign(EvidenceContext.AttestationCheckpoint, body.ToBody()),
            _ => w.Key("checkpoint").Sign(EvidenceContext.Checkpoint, (body with { WriterIdentity = "somebody-else" }).ToBody()),
        };
        File.WriteAllText(w.CheckpointsPath, bad.ToLine() + "\n");

        var r = w.Verify(VerificationProfile.Full, authenticity: true);

        AssertCode(r, code);
        Assert.Equal(authenticity, r.Authenticity.Wire());
        Assert.NotEqual(VerificationStatus.Valid, r.Overall);
    }

    [Fact]
    public async Task A_forged_ledger_entry_with_a_perfect_chain_has_no_signature_and_is_reported()
    {
        await using var w = await SignedWorldAsync(1);
        var real = w.Scan().Records[^1];
        new SdkLedgerAppender().Append(w.LedgerPath, TrailWorld.WriterLabel, "forged", real.Payload.ToDictionary(p => p.Key, p => p.Key == "governanceDecisionId" ? "forged" : p.Value is System.Numerics.BigInteger b ? (long)b : p.Value));
        await Task.Delay(20);
        await w.ExportAsync();

        // The signer refuses it too, because the register does not know the decision.
        Assert.Equal(0, w.Custodian.Attest(TrailWorld.LedgerId, w.LedgerPath, w.AttestationsPath, RegisterExport.Parse(File.ReadAllBytes(w.ExportPath)), TrailWorld.WriterLabel, w.Key("writer"), w.Registry()));
        var r = w.Verify(VerificationProfile.Full, authenticity: true);
        AssertCode(r, "ATT_MISSING");
        AssertCode(r, "REC_UNREGISTERED_ENTRY");
        Assert.Equal(VerificationStatus.Incomplete, r.Overall);
    }

    [Fact]
    public async Task A_rewritten_ledger_no_longer_fits_its_signatures_and_the_signer_refuses_to_sign_a_second_version()
    {
        await using var w = await SignedWorldAsync();
        w.RewriteWholeChain(3, p => p["passed"] = false);

        AssertCode(w.Verify(VerificationProfile.Full, authenticity: true, save: false), "ATT_LEDGER_MISMATCH");
        var e = Assert.Throws<CustodianException>(() => w.Custodian.Attest(TrailWorld.LedgerId, w.LedgerPath, w.AttestationsPath, RegisterExport.Parse(File.ReadAllBytes(w.ExportPath)), TrailWorld.WriterLabel, w.Key("writer"), w.Registry()));
        Assert.Equal("ATT_CONFLICT", e.Code);
    }

    [Theory]
    [InlineData("last attestation removed", "ATT_ROLLBACK_SUSPECTED")]
    [InlineData("first attestation removed", "ATT_REFERENCE_BROKEN")]
    [InlineData("attestation body changed", "SIG_INVALID")]
    public async Task Changes_to_the_attestation_store_are_found(string kind, string code)
    {
        await using var w = await SignedWorldAsync(3);
        var l = File.ReadAllLines(w.AttestationsPath);
        Assert.Equal(3, l.Length);
        string[] changed = kind switch { "last attestation removed" => l[..2], "first attestation removed" => l[1..], _ => [l[0].Replace("\"signedAt\":\"2", "\"signedAt\":\"3"), l[1], l[2]] };
        File.WriteAllText(w.AttestationsPath, string.Concat(changed.Select(x => x + "\n")));

        var r = w.Verify(VerificationProfile.Full, authenticity: true);

        AssertCode(r, code);
        Assert.Equal(AuthenticityStatus.Failed, r.Authenticity);
    }

    // ---------- key life cycle ----------

    [Fact]
    public async Task After_a_planned_key_change_old_signatures_stay_usable_and_new_ones_come_from_the_new_key()
    {
        await using var w = await SignedWorldAsync(1);
        await Task.Delay(20);
        w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), keys => [.. keys.Select(k => k.KeyId == w.Key("writer").KeyId ? k with { State = KeyState.Retired, StateSince = DateTimeOffset.UtcNow, Reason = "ROTATION" } : k), w.Describe("writer2", KeyPurpose.WriterAttestation, TrailWorld.WriterLabel)]);
        await w.DecideManyAsync(1);
        await w.ExportAsync();
        var export = RegisterExport.Parse(File.ReadAllBytes(w.ExportPath));
        Assert.Throws<CustodianException>(() => w.Custodian.Attest(TrailWorld.LedgerId, w.LedgerPath, w.AttestationsPath, export, TrailWorld.WriterLabel, w.Key("writer"), w.Registry())); // the old key no longer signs
        Assert.Equal(1, w.Custodian.Attest(TrailWorld.LedgerId, w.LedgerPath, w.AttestationsPath, export, TrailWorld.WriterLabel, w.Key("writer2"), w.Registry()));
        w.Custodian.CheckpointAttestations(TrailWorld.LedgerId, w.AttestationsPath, w.AnchorsPath, TrailWorld.CustodianLabel, w.Key("checkpoint"), w.Registry());
        w.Custodian.Checkpoint(TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, TrailWorld.CustodianLabel, w.Key("checkpoint"), w.Registry());

        var r = w.Verify(VerificationProfile.Full, authenticity: true);

        Assert.True(r.Overall == VerificationStatus.Valid, string.Join(",", r.Findings.Select(f => f.Code)));
        Assert.Equal(AuthenticityStatus.Partial, r.Authenticity);
    }

    [Fact]
    public async Task A_retired_key_without_a_witness_from_before_is_uncertain_not_forged()
    {
        await using var w = await SignedWorldAsync(1);
        w.ChangeKey("writer", KeyState.Retired, DateTimeOffset.UtcNow);

        var r = w.Verify(VerificationProfile.Full, authenticity: true, change: q => q with { AttestationCheckpointsPath = null }); // no anchors configured

        AssertCode(r, "SIG_KEY_REVOKED_NO_ANCHOR");
        Assert.Equal((VerificationStatus.Unverifiable, AuthenticityStatus.Unverifiable), (r.Overall, r.Authenticity));
    }

    [Fact]
    public async Task A_stolen_key_makes_everything_it_signed_uncertain_even_with_the_custodians_own_dates()
    {
        await using var w = await SignedWorldAsync(1);
        w.ChangeKey("writer", KeyState.Compromised, DateTimeOffset.UtcNow, window: DateTimeOffset.UtcNow);

        var r = w.Verify(VerificationProfile.Full, authenticity: true);

        AssertCode(r, "SIG_KEY_REVOKED_NO_ANCHOR");
        Assert.Equal(AuthenticityStatus.Unverifiable, r.Authenticity);
    }

    [Fact]
    public async Task An_expired_key_cannot_sign()
    {
        await using var w = new TrailWorld();
        w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), _ => [w.Describe("checkpoint", KeyPurpose.Checkpoint, TrailWorld.CustodianLabel, to: DateTimeOffset.UtcNow.AddMinutes(-1))]);
        await w.DecideManyAsync(1);

        var e = Assert.Throws<CustodianException>(() => w.Custodian.Checkpoint(TrailWorld.LedgerId, w.LedgerPath, w.CheckpointsPath, TrailWorld.CustodianLabel, w.Key("checkpoint"), w.Registry()));
        Assert.Equal("SIG_SIGNER_NOT_AUTHORISED", e.Code);
    }

    // ---------- the registry ----------

    [Theory]
    [InlineData("key changed by hand")]
    [InlineData("signed by another root")]
    [InlineData("first version removed")]
    [InlineData("pin does not match")]
    public async Task A_registry_that_does_not_reach_the_pinned_root_is_not_trusted_at_all(string kind)
    {
        await using var w = await SignedWorldAsync(1);
        w.ChangeKey("bob", KeyState.Retired, DateTimeOffset.UtcNow);
        var pin = w.Key("root").KeyId;
        var l = File.ReadAllLines(w.RegistryPath);
        switch (kind)
        {
            case "key changed by hand": File.WriteAllText(w.RegistryPath, l[0] + "\n" + l[1].Replace("Retired", "Active") + "\n"); break;
            case "first version removed": File.WriteAllText(w.RegistryPath, l[1] + "\n"); break;
            case "pin does not match": pin = w.Key("other-root").KeyId; break;
            default:
                File.Delete(w.RegistryPath);
                w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("other-root"), _ => [w.Describe("stranger", KeyPurpose.Checkpoint, TrailWorld.CustodianLabel)]);
                break;
        }

        var r = w.Verify(VerificationProfile.Full, authenticity: true, change: x => x with { PinnedRootKeyId = pin });

        AssertCode(r, "KEY_UNTRUSTED");
        Assert.Equal(AuthenticityStatus.Unverifiable, r.Authenticity);
        Assert.NotEqual(VerificationStatus.Valid, r.Overall);
    }

    [Fact]
    public async Task Going_back_to_an_older_registry_that_hides_a_revocation_is_found()
    {
        await using var w = await SignedWorldAsync(1);
        var old = File.ReadAllBytes(w.RegistryPath);
        w.ChangeKey("writer", KeyState.Compromised, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        w.Verify(VerificationProfile.Full, authenticity: true);
        File.WriteAllBytes(w.RegistryPath, old);

        var r = w.Verify(VerificationProfile.Full, authenticity: true);

        AssertCode(r, "KEY_REGISTRY_ROLLBACK");
        Assert.Equal(AuthenticityStatus.Failed, r.Authenticity);
    }

    [Fact]
    public async Task Missing_and_old_registries_are_told_apart()
    {
        await using var w = await SignedWorldAsync(1);

        var stale = w.Verify(VerificationProfile.Full, authenticity: true, change: x => x with { MaxRegistryAge = TimeSpan.Zero });
        AssertCode(stale, "KEY_TRUST_STALE");
        Assert.Equal(AuthenticityStatus.Unverifiable, stale.Authenticity);
        var gone = w.Verify(VerificationProfile.Full, authenticity: true, change: x => x with { RegistryPath = w.RegistryPath + ".gone" });
        Assert.Equal((VerificationStatus.Unavailable, AuthenticityStatus.Unavailable), (gone.Overall, gone.Authenticity));
    }

    [Fact]
    public async Task Key_history_only_moves_forward()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        w.ChangeKey("writer", KeyState.Compromised, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddHours(-1));
        var before = File.ReadAllBytes(w.RegistryPath);
        var id = w.Key("writer").KeyId;

        Assert.Throws<StrictFormatException>(() => w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), k => k.Where(x => x.KeyId != id)));
        Assert.Throws<StrictFormatException>(() => w.ChangeKey("writer", KeyState.Active, DateTimeOffset.UtcNow));
        Assert.Throws<StrictFormatException>(() => w.ChangeKey("writer", KeyState.Compromised, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        Assert.Throws<StrictFormatException>(() => w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), k => k.Select(x => x with { NotAfter = x.NotAfter.AddYears(1) })));
        Assert.Throws<StrictFormatException>(() => w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), k => k.Select(x => x.KeyId == id ? x with { Purpose = KeyPurpose.Checkpoint } : x)));
        Assert.Equal(before, File.ReadAllBytes(w.RegistryPath)); // a refused change leaves nothing behind
    }

    [Theory]
    [InlineData("procurement-agent")]
    [InlineData("Claude")]
    [InlineData("governance-audit-writer")]
    [InlineData("system")]
    public async Task A_program_can_never_be_registered_as_a_human_reviewer(string label)
    {
        await using var w = new TrailWorld();

        var e = Assert.Throws<CustodianException>(() => w.Custodian.ChangeRegistry(w.RegistryPath, w.Key("root"), _ => [w.Describe("alice", KeyPurpose.IncidentReview, label)]));

        Assert.Equal("KEY_REGISTRATION_REFUSED", e.Code);
    }

    // ---------- private keys ----------

    [Fact]
    public void A_private_key_is_only_ever_stored_encrypted_and_a_wrong_or_short_passphrase_is_refused()
    {
        var path = TrailWorld.KeyFile("stranger");
        var text = File.ReadAllText(path);

        Assert.StartsWith("-----BEGIN ENCRYPTED PRIVATE KEY-----", text);
        Assert.DoesNotContain("PRIVATE", File.ReadAllText(path + ".pub"));
        Assert.ThrowsAny<CryptographicException>(() => EvidenceSigner.Load(path, "the wrong passphrase"));
        Assert.Throws<ArgumentException>(() => EvidenceSigner.Create(path + "2", "short"));
        Assert.Throws<IOException>(() => EvidenceSigner.Create(path, TrailWorld.Passphrase)); // never replaces a key
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(path));
        }

        var plain = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N"));
        using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
        {
            File.WriteAllText(plain, key.ExportPkcs8PrivateKeyPem());
        }

        Assert.Throws<CryptographicException>(() => EvidenceSigner.Load(plain, TrailWorld.Passphrase));
        File.Delete(plain);
    }

    [Fact]
    public void A_signature_from_another_program_is_checked_with_the_same_result()
    {
        // Made with OpenSSL 3, not with this code: an independent opinion on the curve, the hash and the signature form.
        var spki = Convert.FromBase64String(OpenSslVector.PublicKey);
        var envelope = new EvidenceEnvelope(EvidenceContext.Checkpoint, new Dictionary<string, object?> { ["x"] = 1L }, KeyIds.Of(spki), OpenSslVector.Signature);

        Assert.Equal(OpenSslVector.SignedText, Encoding.ASCII.GetString(envelope.SignedBytes()));
        Assert.True(envelope.VerifiesUnder(spki));
        Assert.False((envelope with { Body = new Dictionary<string, object?> { ["x"] = 2L } }).VerifiesUnder(spki));
    }

    [Fact]
    public async Task Many_signers_at_once_sign_every_decision_exactly_once()
    {
        await using var w = new TrailWorld();
        w.SetUpKeys();
        await w.DecideManyAsync(6);
        await w.ExportAsync();
        var export = RegisterExport.Parse(File.ReadAllBytes(w.ExportPath));
        var signer = w.Key("writer");

        var counts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => Task.Run(() => new CustodianService().Attest(TrailWorld.LedgerId, w.LedgerPath, w.AttestationsPath, export, TrailWorld.WriterLabel, signer, w.Registry()))));

        Assert.Equal(6, counts.Sum());
        Assert.Equal(6, EvidenceStore.ReadAll(w.AttestationsPath).Select(e => AttestationRecord.From(e).GovernanceDecisionId).Distinct().Count());
    }
}
