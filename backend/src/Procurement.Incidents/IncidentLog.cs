using System.Numerics;
using System.Text.RegularExpressions;
using AuditLedger.Format;

namespace Procurement.Incidents;

public enum IncidentState
{
    Open,
    UnderReview,
    RecoveryAuthorised,
    RecoveryVerified,
    Closed,
}

public sealed class IncidentRefusedException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

public sealed record IncidentApproval(string Reviewer, string KeyId, DateTimeOffset At);

/// <summary>One incident as it follows from the stored events. It is calculated, never stored, so nobody can set a state directly.</summary>
public sealed record Incident(
    string IncidentId, string LedgerId, string Code, string Component, IncidentPolicy Policy, DateTimeOffset OpenedAt, string FirstReference, long Occurrences, DateTimeOffset LastSeenAt,
    IncidentState State, string EvidenceDigest, IReadOnlyList<IncidentApproval> Approvals, DateTimeOffset? AuthorisedAt, string? SuccessorLedgerId, IReadOnlyList<string> Evidence, string? PreviousIncidentId, bool MayBeClosed = false)
{
    public bool IsOpen => State != IncidentState.Closed;
}

public sealed record IncidentLogView(IReadOnlyList<Incident> Incidents, IReadOnlyList<string> Problems, DateTimeOffset LastEventAt = default);

/// <summary>
/// The incident record (Phase 7): an append-only, linked file of events. States follow from events, and the steps that matter need a person's signed decision, checked against
/// the key registry every time the log is read. So a decision without a good signature, for another incident, or signed with a key that is later found to be stolen, does not
/// count. Limits: events made by programs (opened, observed, evidence, verified) are not signed, so somebody who can write this file can add them; closing still needs a person
/// who signs exactly that state. A small ".head" file notices when the end of the log is cut off, unless both files are changed together.
/// </summary>
public sealed class IncidentLog
{
    private const string Context = "vsl-gov/incident-event/v1";
    private const string AnyLedger = "none";
    private static readonly TimeSpan ClockSkew = TimeSpan.FromMinutes(5);
    private readonly string _path;
    private readonly TimeProvider _time;
    private readonly Func<KeyRegistry?> _registry;
    private readonly TimeSpan _gateLimit;

    /// <param name="path">The incident file. Keep it outside the ledger's folder.</param>
    /// <param name="registry">Gives the trusted key list, or null when there is none. Without it, incidents can be opened but no human decision counts.</param>
    public IncidentLog(string path, Func<KeyRegistry?>? registry = null, TimeProvider? time = null, TimeSpan? gateLimit = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        _path = Path.GetFullPath(path);
        _registry = registry ?? (() => null);
        _time = time ?? TimeProvider.System;
        _gateLimit = gateLimit ?? TimeSpan.FromSeconds(5);
    }

    public IncidentLogView Read()
    {
        var head = ReadHead(); // before the log: a log that grows in between is fine, a log that is shorter than its head is not
        return View(File.Exists(_path) ? EvidenceStore.ReadAll(_path) : [], head);
    }

    public Incident? Find(string incidentId) => Read().Incidents.FirstOrDefault(i => i.IncidentId == incidentId);

    /// <summary>
    /// Opens an incident, or counts one more occurrence when the same problem is already open. Counting changes neither the state nor the evidence a reviewer signed, with one
    /// exception: a problem that comes back after its recovery was verified opens the review again.
    /// </summary>
    public string Report(string code, string component, string? ledgerId, string reference, long occurrences = 1)
    {
        RequireSafe(code, component, ledgerId ?? AnyLedger, reference);
        var id = string.Empty;
        Append((view, _) =>
        {
            var same = view.Incidents.LastOrDefault(i => i.Code == code && i.Component == component && i.LedgerId == (ledgerId ?? AnyLedger));
            if (same is { IsOpen: true, MayBeClosed: false })
            {
                id = same.IncidentId;
                return new() { ["type"] = "OBSERVED", ["incidentId"] = id, ["reference"] = reference, ["occurrences"] = occurrences };
            }

            id = "INC-" + Guid.NewGuid().ToString("N")[..16];
            return new()
            {
                ["type"] = "OPENED", ["incidentId"] = id, ["code"] = code, ["component"] = component, ["ledgerId"] = ledgerId ?? AnyLedger, ["reference"] = reference,
                ["occurrences"] = occurrences, ["previousIncidentId"] = same?.IncidentId,
            };
        });
        return id;
    }

    /// <summary>Adds the fingerprint of a piece of evidence. The file itself stays where it is. New evidence means earlier approvals no longer fit and must be given again.</summary>
    public void AddEvidence(string incidentId, string kind, string sha256)
    {
        RequireSafe(kind);
        if (!Hashing.IsHash(sha256))
        {
            throw new IncidentRefusedException("INC_EVIDENCE_INVALID");
        }

        Append((view, _) =>
        {
            var incident = Require(view, incidentId);
            return incident.State == IncidentState.Closed || incident.MayBeClosed ? throw new IncidentRefusedException("INC_STATE_FORBIDS")
                : new() { ["type"] = "EVIDENCE", ["incidentId"] = incidentId, ["kind"] = kind, ["sha256"] = sha256 };
        });
    }

    /// <summary>
    /// Records a person's signed decision. Refused unless the signature is good, the key is registered for incident review and active now, the name in the decision is the
    /// key's own, the decision names this incident and exactly the evidence that is stored now, and the step is allowed in the present state.
    /// </summary>
    public Incident Review(EvidenceEnvelope signedDecision)
    {
        Append((view, registry) =>
        {
            // Judged at the time the event will carry. Otherwise a decision could be stored now and never count.
            var now = _time.GetUtcNow();
            if (view.LastEventAt > now + ClockSkew)
            {
                throw new IncidentRefusedException("INC_CLOCK_BEHIND_LOG"); // the log holds an event from the future: this computer's clock is, or was, wrong. People must look at it
            }

            var problem = Judge(view, registry, signedDecision, view.LastEventAt > now ? view.LastEventAt : now, out var review);
            if (problem is null && review!.Action == ReviewAction.Close && !ApproversAreActive(Require(view, review.IncidentId)))
            {
                problem = "INC_APPROVER_NOT_ACTIVE"; // an approval of somebody whose key is no longer active cannot help to close anything. Reject the recovery and let two active people decide
            }

            return problem is null ? new() { ["type"] = "REVIEWED", ["incidentId"] = review!.IncidentId, ["decision"] = signedDecision.ToLine(), ["registryVersion"] = (long)registry!.Version, ["registryDigest"] = registry.Digest } : throw new IncidentRefusedException(problem);
        });
        return Find(IncidentReviewRecord.From(signedDecision).IncidentId)!;
    }

    /// <summary>
    /// Shows that recovery worked, for anything that touches recorded evidence. It must be the NEWEST report in an unbroken chain of stored verifier reports: VALID, for this
    /// ledger or its authorised successor, wide enough for the class, started after the recovery was authorised, and with nothing left "in flight". It must also be about the
    /// ledger file that is really in use, exactly as it is now: a report about a copy, or about only the first part of the file, proves nothing. If records were added since, run the
    /// verifier again.
    /// </summary>
    /// <param name="ledgerInUse">The path of the ledger in use, taken from its custody record.</param>
    public Incident RecordVerification(string incidentId, string reportsFolder, string ledgerInUse)
    {
        var incident = Find(incidentId) ?? throw new IncidentRefusedException("INC_NOT_FOUND");
        StoredReport? newest;
        try
        {
            newest = ReportChain.Load(reportsFolder).LastOrDefault(r => r.Text("ledgerId") == (incident.SuccessorLedgerId ?? incident.LedgerId));
        }
        catch (Exception ex) when (ex is StrictFormatException or IOException or UnauthorizedAccessException)
        {
            newest = null;
        }

        if (newest is not null)
        {
            var now = LedgerSnapshot.Take(ledgerInUse);
            if (now.FailureCode is not null || Hashing.Sha256Hex(now.Bytes) != newest.Text("ledgerSha256"))
            {
                throw new IncidentRefusedException("INC_REPORT_IS_ABOUT_ANOTHER_FILE");
            }
        }

        return newest is null ? throw new IncidentRefusedException("INC_VERIFICATION_INSUFFICIENT") : Verified(incidentId, newest.Sha256, i => ReportProvesRecovery(i, newest));
    }

    /// <summary>For problems that cannot have touched recorded evidence (an outage, a failed evaluation): any file a person can point to, kept by its fingerprint.</summary>
    public Incident RecordOtherEvidence(string incidentId, byte[] evidenceFile) => Verified(incidentId, Hashing.Sha256Hex(evidenceFile), i => !i.Policy.NeedsVerifierReport);

    private Incident Verified(string incidentId, string sha, Func<Incident, bool> proves)
    {
        Append((view, _) =>
        {
            var incident = Require(view, incidentId);
            if (incident.State != IncidentState.RecoveryAuthorised)
            {
                throw new IncidentRefusedException("INC_STATE_FORBIDS");
            }

            if (!proves(incident))
            {
                throw new IncidentRefusedException("INC_VERIFICATION_INSUFFICIENT");
            }

            return new() { ["type"] = "VERIFIED", ["incidentId"] = incidentId, ["sha256"] = sha };
        });
        return Find(incidentId)!;
    }

    private static bool ReportProvesRecovery(Incident incident, StoredReport r)
    {
        var profile = r.Text("profile");
        return r.Text("overallStatus") == "VALID" && r.Whole("decisionsInFlight") == 0 && r.StartedAt > incident.AuthorisedAt && incident.Policy.Class switch
        {
            FailureClass.LedgerIntegrity or FailureClass.CheckpointIntegrity => profile is "CHECKPOINTED" or "FULL",
            FailureClass.WriterAuthenticity => profile is "CHECKPOINTED" or "FULL" && r.Text("authenticityStatus") is "AUTH_PARTIAL" or "AUTH_VERIFIED",
            // After a move to a successor a FULL run goes on naming what was lost with the old ledger. That is true and stays visible, so it cannot be the test for the new one.
            _ => profile is "FULL" || (profile is "CHECKPOINTED" && incident.SuccessorLedgerId is not null),
        };
    }

    /// <summary>
    /// True when the key of every approval is active right now. A key that was retired after its owner approved keeps its old decisions readable, but nobody can act on them any
    /// more: a time in this file is no proof that the approval was given before the key was retired.
    /// </summary>
    public bool ApproversAreActive(Incident incident) =>
        TryRegistry() is { } registry && incident.Approvals.Count > 0 && incident.Approvals.All(a => registry.Find(a.KeyId) is { State: KeyState.Active } k && k.NotAfter > _time.GetUtcNow());

    /// <summary>Sets a half-written last line aside (see <see cref="EvidenceStore.SetAsideTornLine"/>). Refused when the complete lines are not a sound log that still holds every event the head file knows of.</summary>
    public TornLine SetAsideTornLine(DateTimeOffset now) =>
        EvidenceStore.SetAsideTornLine(_path, _gateLimit, now, stored => !View(stored, ReadHead()).Problems.Contains("INC_LOG_BROKEN"));

    // ---------- events to states ----------

    private static Incident Require(IncidentLogView view, string id) => view.Incidents.FirstOrDefault(i => i.IncidentId == id) ?? throw new IncidentRefusedException("INC_NOT_FOUND");

    private string HeadPath => _path + ".head";

    private void Append(Func<IncidentLogView, KeyRegistry?, Dictionary<string, object?>> build)
    {
        EvidenceStore.Append(_path, _gateLimit, stored =>
        {
            var next = Next(stored, build);

            // Written BEFORE the event itself, still inside the gate: "at least this much must be there". The new event is not named yet, so a crash in between leaves no false alarm.
            DurableFile.Replace(HeadPath, System.Text.Encoding.ASCII.GetBytes(CanonicalJson.Text(new Dictionary<string, object?> { ["count"] = (long)stored.Count, ["digest"] = stored.Count > 0 ? stored[^1].Digest() : null })));
            return next;
        });
        try
        {
            EvidenceStore.Append(_path, _gateLimit, stored =>
            {
                DurableFile.Replace(HeadPath, System.Text.Encoding.ASCII.GetBytes(CanonicalJson.Text(new Dictionary<string, object?> { ["count"] = (long)stored.Count, ["digest"] = stored[^1].Digest() })));
                return null;
            });
        }
        catch (Exception ex) when (ex is TimeoutException or IOException or UnauthorizedAccessException)
        {
            // The event itself is stored. The head stays one behind until the next event, which is allowed.
        }
    }

    /// <summary>How many events there must be at least, and the digest of the last of those. Null = there is no head file. Count -1 = it cannot be read.</summary>
    private (long Count, string? Digest)? ReadHead()
    {
        try
        {
            var head = StrictJson.ParseObject(DurableFile.ReadShared(HeadPath));
            return ((long)(BigInteger)head["count"]!, (string?)head["digest"]);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or StrictFormatException or KeyNotFoundException or InvalidCastException or NullReferenceException or OverflowException)
        {
            return (-1, null);
        }
    }

    private static bool HeadFits((long Count, string? Digest)? head, IReadOnlyList<EvidenceEnvelope> stored) => head switch
    {
        null => stored.Count == 0,
        (0, null) => true,
        ( > 0, _) h => h.Count <= stored.Count && h.Digest == stored[(int)h.Count - 1].Digest(),
        _ => false,
    };

    private EvidenceEnvelope Next(IReadOnlyList<EvidenceEnvelope> stored, Func<IncidentLogView, KeyRegistry?, Dictionary<string, object?>> build)
    {
        var view = View(stored, ReadHead());
        if (view.Problems.Contains("INC_LOG_BROKEN"))
        {
            throw new IncidentRefusedException("INC_LOG_BROKEN"); // a damaged log is never extended, so the damage cannot be buried
        }

        var body = build(view, TryRegistry());
        // Event times never go backwards, also when the clock does.
        var now = _time.GetUtcNow();
        var last = stored.Count > 0 ? Times.Parse((string)stored[^1].Body["at"]!) : now;
        body["at"] = Times.Text(now > last ? now : last);
        body["previousDigest"] = stored.Count > 0 ? stored[^1].Digest() : null;
        return EvidenceEnvelope.Unsigned(Context, body);
    }

    private KeyRegistry? TryRegistry()
    {
        try
        {
            return _registry();
        }
        catch (Exception ex) when (ex is StrictFormatException or IOException or UnauthorizedAccessException)
        {
            return null; // no trusted key list: no human decision can be accepted, and the incident stays open
        }
    }

    private IncidentLogView View(IReadOnlyList<EvidenceEnvelope> stored, (long Count, string? Digest)? head)
    {
        var registry = TryRegistry();
        var incidents = new List<Incident>();
        var problems = new List<string>();
        if (!HeadFits(head, stored))
        {
            problems.Add("INC_LOG_BROKEN"); // the end was cut off, or the log and its head do not belong together
        }

        string? previous = null;
        var lastAt = DateTimeOffset.MinValue;
        foreach (var envelope in stored)
        {
            var digest = envelope.Digest();
            try
            {
                var b = envelope.Body;
                if (envelope.Context != Context || (string?)b["previousDigest"] != previous)
                {
                    problems.Add("INC_LOG_BROKEN");
                    break;
                }

                var id = (string)b["incidentId"]!;
                var at = Times.Parse((string)b["at"]!);
                if (at < lastAt)
                {
                    problems.Add("INC_LOG_BROKEN");
                    break;
                }

                lastAt = at;
                var index = incidents.FindIndex(i => i.IncidentId == id);
                var type = (string)b["type"]!;
                if (type == "OPENED")
                {
                    var code = (string)b["code"]!;
                    incidents.Add(new Incident(id, (string)b["ledgerId"]!, code, (string)b["component"]!, IncidentPolicy.For(code), at, (string)b["reference"]!, (long)(BigInteger)b["occurrences"]!, at,
                        IncidentState.Open, digest, [], null, null, [], (string?)b["previousIncidentId"]));
                }
                else if (index < 0)
                {
                    problems.Add("INC_LOG_BROKEN");
                    break;
                }
                else
                {
                    var i = incidents[index];
                    switch (type)
                    {
                        case "OBSERVED":
                            i = i with { Occurrences = i.Occurrences + (long)(BigInteger)b["occurrences"]!, LastSeenAt = at };
                            if (i.State == IncidentState.RecoveryVerified)
                            {
                                i = i with { State = IncidentState.UnderReview, Approvals = [], AuthorisedAt = null, EvidenceDigest = digest };
                            }

                            break;
                        case "EVIDENCE":
                            i = i with { Evidence = [.. i.Evidence, (string)b["sha256"]!], EvidenceDigest = digest, Approvals = [], AuthorisedAt = null, State = i.State is IncidentState.RecoveryAuthorised or IncidentState.RecoveryVerified ? IncidentState.UnderReview : i.State };
                            break;
                        case "VERIFIED":
                            // Counts only when the recovery really was authorised: after a reviewer's key is withdrawn it may not be any more.
                            if (i.State == IncidentState.RecoveryAuthorised)
                            {
                                i = i with { Evidence = [.. i.Evidence, (string)b["sha256"]!], EvidenceDigest = digest, State = IncidentState.RecoveryVerified };
                            }

                            break;
                        case "REVIEWED":
                            var decision = EvidenceEnvelope.Parse(System.Text.Encoding.ASCII.GetBytes((string)b["decision"]!));
                            var problem = Judge(new IncidentLogView(incidents, problems), registry, decision, at, out var review);
                            if (problem is null && review!.IncidentId != id)
                            {
                                problem = "INC_DECISION_FOR_ANOTHER_INCIDENT"; // a person's decision about one incident says nothing about any other
                            }

                            if (problem is null && (b["registryVersion"] is not BigInteger v || b["registryDigest"] is not string known || v < 1 || v > registry!.Version || registry.DigestOf((int)v) != known))
                            {
                                problem = "KEY_REGISTRY_ROLLBACK"; // the key list is older than, or different from, the one this decision was accepted under
                            }

                            if (problem is null)
                            {
                                i = Apply(i, review!, decision.KeyId!, at, digest);
                            }
                            else
                            {
                                problems.Add($"INC_REVIEW_NOT_COUNTED:{id}:{problem}");
                                if (decision.Body.GetValueOrDefault("action") is ReviewAction.Close)
                                {
                                    i = i with { MayBeClosed = true }; // this reader cannot tell, so a new occurrence must get its own incident
                                }
                            }

                            break;
                        default:
                            problems.Add("INC_LOG_BROKEN");
                            break;
                    }

                    incidents[index] = i;
                }
            }
            catch (Exception ex) when (ex is KeyNotFoundException or InvalidCastException or FormatException or NullReferenceException or StrictFormatException or OverflowException or ArgumentException)
            {
                problems.Add("INC_LOG_BROKEN");
                break;
            }

            previous = digest;
        }

        return new IncidentLogView(incidents, problems, lastAt == DateTimeOffset.MinValue ? default : lastAt);
    }

    private static string? Judge(IncidentLogView view, KeyRegistry? registry, EvidenceEnvelope decision, DateTimeOffset at, out IncidentReviewRecord? review)
    {
        review = null;
        if (registry is null)
        {
            return "INC_NO_TRUSTED_REGISTRY";
        }

        IncidentReviewRecord r;
        try
        {
            r = IncidentReviewRecord.From(decision);
        }
        catch (StrictFormatException)
        {
            return "SIG_METADATA_INVALID";
        }

        var incident = view.Incidents.FirstOrDefault(i => i.IncidentId == r.IncidentId);
        if (incident is null)
        {
            return "INC_NOT_FOUND";
        }

        var signature = registry.Judge(decision, EvidenceContext.IncidentReview, incident.LedgerId, at, at);
        if (signature != "SIG_VALID_LIMITED")
        {
            return signature;
        }

        if (registry.Find(decision.KeyId)!.IdentityLabel != r.Reviewer)
        {
            return "SIG_SIGNER_NOT_AUTHORISED";
        }

        if (!ReviewAction.IsKnown(r.Action) || !Regex.IsMatch(r.ReasonCode, @"^[A-Z0-9_]{3,64}\z"))
        {
            return "INC_DECISION_INVALID";
        }

        if (r.EvidenceDigest != incident.EvidenceDigest)
        {
            return "INC_EVIDENCE_CHANGED"; // the person decided on something else than what is stored now (this also stops a replayed decision)
        }

        if (r.DecidedAt > at + ClockSkew || r.DecidedAt < incident.OpenedAt - ClockSkew)
        {
            return "INC_DECISION_TIME_INVALID";
        }

        var allowed = r.Action switch
        {
            ReviewAction.Acknowledge => incident.State == IncidentState.Open,
            ReviewAction.AuthoriseRecovery => incident.State == IncidentState.UnderReview,
            ReviewAction.RejectRecovery => incident.State is IncidentState.UnderReview or IncidentState.RecoveryAuthorised or IncidentState.RecoveryVerified,
            _ => incident.State == IncidentState.RecoveryVerified,
        };
        if (!allowed || (r.SuccessorLedgerId is not null && r.Action != ReviewAction.AuthoriseRecovery))
        {
            return "INC_STATE_FORBIDS";
        }

        if (r.Action == ReviewAction.AuthoriseRecovery)
        {
            if (incident.Approvals.Any(a => a.KeyId == decision.KeyId || string.Equals(a.Reviewer, r.Reviewer, StringComparison.OrdinalIgnoreCase)))
            {
                return "INC_SECOND_PERSON_REQUIRED";
            }

            if (incident.Approvals.Count > 0 && incident.SuccessorLedgerId != r.SuccessorLedgerId)
            {
                return "INC_APPROVALS_DISAGREE";
            }
        }

        review = r;
        return null;
    }

    private static Incident Apply(Incident i, IncidentReviewRecord r, string keyId, DateTimeOffset at, string digest)
    {
        i = i with { EvidenceDigest = digest };
        switch (r.Action)
        {
            case ReviewAction.Acknowledge:
                return i with { State = IncidentState.UnderReview };
            case ReviewAction.RejectRecovery:
                return i with { State = IncidentState.UnderReview, Approvals = [], AuthorisedAt = null, SuccessorLedgerId = null };
            case ReviewAction.Close:
                return i with { State = IncidentState.Closed };
            default:
                var approvals = i.Approvals.Append(new IncidentApproval(r.Reviewer, keyId, at)).ToList();
                var enough = DifferentPeople(approvals) >= i.Policy.ApprovalsNeeded;
                return i with { Approvals = approvals, SuccessorLedgerId = r.SuccessorLedgerId, State = enough ? IncidentState.RecoveryAuthorised : i.State, AuthorisedAt = enough ? at : null };
        }
    }

    /// <summary>How many different people approved: one person is one key AND one name, whichever gives the smaller number.</summary>
    public static int DifferentPeople(IReadOnlyList<IncidentApproval> approvals) =>
        Math.Min(approvals.Select(a => a.KeyId).Distinct(StringComparer.Ordinal).Count(), approvals.Select(a => a.Reviewer).Distinct(StringComparer.OrdinalIgnoreCase).Count());

    private static void RequireSafe(params string[] values)
    {
        if (values.Any(v => !Regex.IsMatch(v, @"^[A-Za-z0-9._:-]{1,128}\z")))
        {
            throw new IncidentRefusedException("INC_VALUE_NOT_ALLOWED"); // free text never enters the record
        }
    }
}
