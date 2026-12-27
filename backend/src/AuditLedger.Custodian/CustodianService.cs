using AuditLedger.Format;
using AuditLedger.Signing;

namespace AuditLedger.Custodian;

public sealed class CustodianException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>
/// Keeps independent witnesses of the ledger: checkpoints (Phase 5) and signatures (Phase 6). It reads the ledger itself, with the strict reader, and asks the writer nothing.
/// It only adds to its stores. It never changes or deletes a record, and it has no way to write the ledger.
/// </summary>
public sealed class CustodianService(TimeProvider? time = null)
{
    private static readonly TimeSpan GateLimit = TimeSpan.FromSeconds(10);
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>
    /// Records where the ledger ends now. The end is recorded as it is seen, even when the ledger looks wrong: a witness writes down what exists and the verifier judges it.
    /// Returns null when the end has not moved since the last checkpoint. Without a signer the checkpoint is unsigned and is reported as such.
    /// </summary>
    public EvidenceEnvelope? Checkpoint(string ledgerId, string ledgerPath, string checkpointsPath, string identity, EvidenceSigner? signer = null, KeyRegistry? registry = null)
    {
        RequireUsableKey(signer, registry, KeyPurpose.Checkpoint, ledgerId, identity);
        RequireSeparateFolder(ledgerPath, checkpointsPath);
        return EvidenceStore.Append(checkpointsPath, GateLimit, stored =>
        {
            var readAt = _time.GetUtcNow();
            var scan = Read(ledgerPath);
            if (scan.Tip is not { } tip)
            {
                throw new CustodianException("CKPT_LEDGER_HAS_NO_ENTRY");
            }

            var last = stored.Count > 0 ? LedgerCheckpointRecord.From(stored[^1]) : null;
            if (last is not null && last.LedgerId != ledgerId)
            {
                throw new CustodianException("CKPT_LEDGER_ID_MISMATCH"); // one store per ledger
            }

            if (last is not null && last.Sequence == tip.Sequence && last.EntryHash == tip.EntryHash)
            {
                return null;
            }

            var decision = scan.Records.LastOrDefault(r => AuditContract.RoleOf(r.Payload) is AuditContract.Summary or AuditContract.EvaluationError)?.DecisionId;
            var body = new LedgerCheckpointRecord(ledgerId, tip.Sequence, tip.EntryHash, readAt, decision, stored.Count > 0 ? stored[^1].Digest() : null, "1", _time.GetUtcNow(), identity).ToBody();
            return signer is null ? EvidenceEnvelope.Unsigned(EvidenceContext.Checkpoint, body) : signer.Sign(EvidenceContext.Checkpoint, body);
        });
    }

    /// <summary>
    /// Signs the entries of registered decisions that are not signed yet, one statement per decision. It refuses a ledger that is not completely sound, a second hash for a
    /// sequence it already signed, an entry whose label is not the expected writer, and any decision the register export does not know. Returns how many statements it added.
    /// </summary>
    public int Attest(string ledgerId, string ledgerPath, string attestationsPath, RegisterExport register, string writerLabel, EvidenceSigner signer, KeyRegistry registry)
    {
        RequireUsableKey(signer, registry, KeyPurpose.WriterAttestation, ledgerId, writerLabel);
        RequireSeparateFolder(ledgerPath, attestationsPath);
        var registered = register.Decisions.Select(d => d.GovernanceDecisionId).ToHashSet(StringComparer.Ordinal);
        var added = 0;
        while (EvidenceStore.Append(attestationsPath, GateLimit, stored =>
               {
                   var scan = Read(ledgerPath);
                   if (!scan.IsClean)
                   {
                       throw new CustodianException("ATT_LEDGER_NOT_SOUND");
                   }

                   var signed = new Dictionary<long, string>();
                   foreach (var (sequence, hash) in stored.SelectMany(e => AttestationRecord.From(e).Entries))
                   {
                       signed[sequence] = hash;
                       if (sequence >= scan.Records.Count || scan.Records[(int)sequence].EntryHash != hash)
                       {
                           throw new CustodianException("ATT_CONFLICT"); // the ledger no longer holds what was signed: never sign a second version
                       }
                   }

                   var next = scan.Records.Where(r => !signed.ContainsKey(r.Sequence)).GroupBy(r => r.DecisionId)
                       .FirstOrDefault(g => g.Key is not null && registered.Contains(g.Key) && g.All(r => r.IdentityKey == writerLabel && AuditContract.FirstViolation(r.Payload) is null));
                   return next is null ? null : signer.Sign(EvidenceContext.Attestation, new AttestationRecord(ledgerId, next.Key!, next.Select(r => ((long)r.Sequence, r.EntryHash)).ToList(),
                       stored.Count > 0 ? stored[^1].Digest() : null, _time.GetUtcNow(), writerLabel).ToBody());
               }) is not null)
        {
            added++;
        }

        return added;
    }

    /// <summary>A witness of the attestation store, so attestations cannot quietly disappear or appear later with an old date.</summary>
    public EvidenceEnvelope? CheckpointAttestations(string ledgerId, string attestationsPath, string anchorsPath, string identity, EvidenceSigner signer, KeyRegistry registry)
    {
        RequireUsableKey(signer, registry, KeyPurpose.Checkpoint, ledgerId, identity);
        return EvidenceStore.Append(anchorsPath, GateLimit, stored =>
        {
            var attestations = EvidenceStore.ReadAll(attestationsPath);
            var last = stored.Count > 0 ? AttestationCheckpointRecord.From(stored[^1]) : null;
            if (attestations.Count == 0 || last?.HeadDigest == attestations[^1].Digest())
            {
                return null;
            }

            return signer.Sign(EvidenceContext.AttestationCheckpoint, new AttestationCheckpointRecord(ledgerId, attestations.Count, attestations[^1].Digest(), stored.Count > 0 ? stored[^1].Digest() : null, _time.GetUtcNow(), identity).ToBody());
        });
    }

    // ---------- key registry ----------

    /// <summary>Adds a new signed version of the key list. <paramref name="change"/> gets the current keys and returns the new full list. History rules are checked before it is stored.</summary>
    public KeyRegistry ChangeRegistry(string registryPath, EvidenceSigner root, Func<IReadOnlyCollection<RegisteredKey>, IEnumerable<RegisteredKey>> change)
    {
        KeyRegistry? result = null;
        EvidenceStore.Append(registryPath, GateLimit, stored =>
        {
            var current = stored.Count == 0 ? null : KeyRegistry.FromEnvelopes(stored, root.KeyId);
            var next = change(current?.Keys ?? []).ToList();
            foreach (var key in next)
            {
                RequireSensible(key, root.KeyId);
            }

            var envelope = root.Sign(EvidenceContext.Registry, KeyRegistry.Body((current?.Version ?? 0) + 1, current?.Digest, _time.GetUtcNow(), root.PublicKey, next));
            result = KeyRegistry.FromEnvelopes([.. stored, envelope], root.KeyId); // a change that breaks history is refused here, before anything is written
            return envelope;
        });
        return result!;
    }

    /// <summary>
    /// Words that name programs. A reviewer label with one of them as a part is refused. This only catches honest mistakes: a list of words cannot prove that a label belongs to
    /// a person. That is the duty of whoever holds the root key.
    /// </summary>
    private static readonly HashSet<string> MachineWords = new(StringComparer.OrdinalIgnoreCase) { "agent", "ai", "llm", "writer", "service", "system", "assistant", "claude", "gpt", "model", "bot", "custodian", "verifier" };

    private static void RequireSensible(RegisteredKey key, string rootKeyId)
    {
        if (key.KeyId == rootKeyId || key.Purpose is not (KeyPurpose.Checkpoint or KeyPurpose.WriterAttestation or KeyPurpose.IncidentReview) || key.NotAfter <= key.NotBefore
            || string.IsNullOrWhiteSpace(key.IdentityLabel) || string.IsNullOrWhiteSpace(key.OwnerRole) || (key.LedgerId == "*" && key.Purpose != KeyPurpose.IncidentReview)
            || (key.State != KeyState.Active && key.StateSince is null) || (key.State == KeyState.Compromised && key.CompromiseWindowStart is null)
            || (key.Purpose == KeyPurpose.IncidentReview && key.IdentityLabel.Split('.', '-', '_', ' ', '@').Any(MachineWords.Contains)))
        {
            throw new CustodianException("KEY_REGISTRATION_REFUSED");
        }
    }

    private void RequireUsableKey(EvidenceSigner? signer, KeyRegistry? registry, string purpose, string ledgerId, string identity)
    {
        if (signer is null)
        {
            return;
        }

        var now = _time.GetUtcNow();
        var key = registry?.Find(signer.KeyId);
        if (key is null || key.Purpose != purpose || key.LedgerId != ledgerId || key.IdentityLabel != identity || key.State != KeyState.Active || now < key.NotBefore || now > key.NotAfter)
        {
            throw new CustodianException("SIG_SIGNER_NOT_AUTHORISED");
        }
    }

    private static void RequireSeparateFolder(string ledgerPath, string storePath)
    {
        if (DurableFile.LiesIn(ledgerPath, Path.GetDirectoryName(Path.GetFullPath(storePath))!) || DurableFile.LiesIn(storePath, Path.GetDirectoryName(Path.GetFullPath(ledgerPath))!))
        {
            throw new CustodianException("CKPT_STORE_NOT_SEPARATE");
        }
    }

    private static LedgerScan Read(string ledgerPath)
    {
        var snapshot = LedgerSnapshot.Take(ledgerPath);
        return snapshot.FailureCode is { } code ? throw new CustodianException(code) : LedgerScan.Read(snapshot.Bytes);
    }
}
