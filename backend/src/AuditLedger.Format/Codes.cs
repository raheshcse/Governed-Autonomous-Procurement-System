namespace AuditLedger.Format;

/// <summary>The six verification statuses (Phase 7.3.3 section 10.1, PROPOSED terminology). VALID never means authentic, complete or correct.</summary>
public enum VerificationStatus
{
    Valid,
    Unverifiable,
    Unavailable,
    Incomplete,
    CheckpointMismatch,
    Invalid,
}

/// <summary>Who wrote the evidence is a separate question from whether the chain is intact. <see cref="Verified"/> needs independent time evidence, which this project does not have, so it is never returned.</summary>
public enum AuthenticityStatus
{
    NotAssessed,
    Verified,
    Partial,
    Unverifiable,
    Unavailable,
    Failed,
}

public enum FindingSeverity
{
    Note,
    Alert,
    Error,
}

/// <summary>One finding. It holds codes, positions and hashes only, never payload content.</summary>
public sealed record Finding(string Code, string Property, FindingSeverity Severity, int? Line = null, long? Sequence = null, string? Reference = null, string? Expected = null, string? Found = null, bool Conditional = false);

public static class Property
{
    public const string File = "file";
    public const string Record = "record";
    public const string Chain = "chain";
    public const string Checkpoint = "checkpoint";
    public const string Register = "register";
    public const string Authenticity = "authenticity";
    public const string Report = "report";
}

/// <summary>Finding codes and the status each one leads to. An unknown code is treated as an error, never ignored.</summary>
public static class Codes
{
    public const string FileMissing = "LEDGER_FILE_MISSING";
    public const string PathInvalid = "LEDGER_PATH_INVALID";
    public const string OpenDenied = "LEDGER_OPEN_DENIED";
    public const string Unstable = "LEDGER_SNAPSHOT_UNSTABLE";
    public const string TooLarge = "LEDGER_TOO_LARGE";
    public const string EmptyUnconfirmed = "LEDGER_EMPTY_UNCONFIRMED";
    public const string PrefixChanged = "LEDGER_PREFIX_CHANGED";
    public const string EncodingInvalid = "FMT_ENCODING_INVALID";
    public const string BomPresent = "FMT_BOM_PRESENT";
    public const string CrPresent = "FMT_CR_PRESENT";
    public const string FinalNewlineMissing = "FMT_FINAL_NEWLINE_MISSING";
    public const string BlankLine = "FMT_BLANK_LINE";
    public const string LineTooLong = "FMT_LINE_TOO_LONG";
    public const string LineTruncated = "FMT_LINE_TRUNCATED";
    public const string JsonMalformed = "FMT_JSON_MALFORMED";
    public const string LineNotObject = "FMT_LINE_NOT_OBJECT";
    public const string FieldMissing = "FMT_FIELD_MISSING";
    public const string FieldUnknown = "FMT_FIELD_UNKNOWN";
    public const string KeyDuplicate = "FMT_KEY_DUPLICATE";
    public const string TypeInvalid = "FMT_TYPE_INVALID";
    public const string NumberInvalid = "FMT_NUMBER_INVALID";
    public const string NumberOutOfRange = "FMT_NUMBER_OUT_OF_RANGE";
    public const string UnicodeInvalid = "FMT_UNICODE_INVALID";
    public const string EntryTypeUnknown = "FMT_ENTRY_TYPE_UNKNOWN";
    public const string SchemaUnsupported = "FMT_SCHEMA_UNSUPPORTED";
    public const string NonCanonicalLine = "FMT_NONCANONICAL_LINE";
    public const string GenesisInvalid = "CHAIN_GENESIS_INVALID";
    public const string SequenceGap = "CHAIN_SEQUENCE_GAP";
    public const string SequenceDuplicate = "CHAIN_SEQUENCE_DUPLICATE";
    public const string SequenceOrder = "CHAIN_SEQUENCE_ORDER";
    public const string PrevHashMismatch = "CHAIN_PREV_HASH_MISMATCH";
    public const string HashMismatch = "CHAIN_HASH_MISMATCH";
    public const string EntryIdDuplicate = "CHAIN_ENTRY_ID_DUPLICATE";
    public const string TimestampRegression = "CHAIN_TIMESTAMP_REGRESSION";

    public const string TimestampInFuture = "CHAIN_TIMESTAMP_IN_FUTURE";

    private static readonly HashSet<string> UnverifiableCodes = new(StringComparer.Ordinal)
    {
        EmptyUnconfirmed, TimestampInFuture, "REC_EXPORT_STALE", "REC_REGISTER_TIME_IN_FUTURE", "REC_ENTRY_NOT_IN_EXPORT", "ATT_ANCHORS_EMPTY", LineTooLong, UnicodeInvalid, EntryTypeUnknown, SchemaUnsupported, NumberOutOfRange,
        "CKPT_NONE_SUPPLIED", "CKPT_HASH_FORMAT", "CKPT_TIMESTAMP_ANOMALY",
        "SIG_KEY_UNKNOWN", "SIG_KEY_REVOKED_NO_ANCHOR", "SIG_KEY_EXPIRED", "SIG_KEY_NOT_YET_VALID", "SIG_ALG_UNSUPPORTED", "SIG_FORMAT_UNSUPPORTED", "SIG_MISSING",
        "KEY_UNTRUSTED", "KEY_TRUST_STALE",
    };

    private static readonly HashSet<string> UnavailableCodes = new(StringComparer.Ordinal)
    {
        FileMissing, PathInvalid, OpenDenied, Unstable, TooLarge,
        "CKPT_STORE_UNAVAILABLE", "REC_REGISTER_UNAVAILABLE", "REC_PREDECESSOR_UNAVAILABLE", "REC_RECONCILIATION_FAILED", "ATT_STORE_UNAVAILABLE", "KEY_STORE_UNAVAILABLE", "VER_REPORT_HISTORY_UNAVAILABLE", "VER_RUN_FAILED",
    };

    public static VerificationStatus StatusOf(Finding f)
    {
        if (f.Severity != FindingSeverity.Error)
        {
            return VerificationStatus.Valid;
        }

        if (UnverifiableCodes.Contains(f.Code))
        {
            return VerificationStatus.Unverifiable;
        }

        if (UnavailableCodes.Contains(f.Code))
        {
            return VerificationStatus.Unavailable;
        }

        if (f.Code.StartsWith("REC_", StringComparison.Ordinal) || f.Code == "ATT_MISSING")
        {
            return VerificationStatus.Incomplete;
        }

        if (f.Code.StartsWith("CKPT_", StringComparison.Ordinal) || f.Code.StartsWith("SIG_", StringComparison.Ordinal) || f.Code.StartsWith("ATT_", StringComparison.Ordinal)
            || f.Code.StartsWith("KEY_", StringComparison.Ordinal) || f.Code == PrefixChanged)
        {
            return VerificationStatus.CheckpointMismatch;
        }

        return VerificationStatus.Invalid;
    }

    /// <summary>True for an error that stops new appends: broken or contradicted evidence, or a record nobody can explain. Records that are only missing do not count.</summary>
    public static bool StopsAppends(string code) =>
        StatusOf(new Finding(code, Property.File, FindingSeverity.Error)) is VerificationStatus.Invalid or VerificationStatus.CheckpointMismatch
        || code is "REC_UNREGISTERED_ENTRY" or "REC_UNEXPECTED_ENTRY" or "REC_DUPLICATE_ROLE" or "REC_DUPLICATE_REGISTER_ID" or "REC_OUTCOME_INCONSISTENT" or "REC_FIELD_DISAGREEMENT" or "REC_PAYLOAD_CONTRACT_VIOLATION";

    /// <summary>
    /// The headline status (section 10.3): an unreadable ledger first, then INVALID, CHECKPOINT_MISMATCH, INCOMPLETE, another unreadable input, UNVERIFIABLE, VALID.
    /// So an outage can never hide a positive failure.
    /// </summary>
    public static VerificationStatus Overall(IEnumerable<Finding> findings)
    {
        var list = findings.Select(f => (f, s: StatusOf(f))).ToList();
        if (list.Any(x => x.s == VerificationStatus.Unavailable && x.f.Property == Property.File))
        {
            return VerificationStatus.Unavailable;
        }

        foreach (var s in new[] { VerificationStatus.Invalid, VerificationStatus.CheckpointMismatch, VerificationStatus.Incomplete, VerificationStatus.Unavailable, VerificationStatus.Unverifiable })
        {
            if (list.Any(x => x.s == s))
            {
                return s;
            }
        }

        return VerificationStatus.Valid;
    }

    public static string Wire(this VerificationStatus s) => s switch
    {
        VerificationStatus.Valid => "VALID",
        VerificationStatus.Invalid => "INVALID",
        VerificationStatus.Incomplete => "INCOMPLETE",
        VerificationStatus.CheckpointMismatch => "CHECKPOINT_MISMATCH",
        VerificationStatus.Unverifiable => "UNVERIFIABLE",
        _ => "UNAVAILABLE",
    };

    public static string Wire(this AuthenticityStatus s) => s switch
    {
        AuthenticityStatus.NotAssessed => "AUTH_NOT_ASSESSED",
        AuthenticityStatus.Verified => "AUTH_VERIFIED",
        AuthenticityStatus.Partial => "AUTH_PARTIAL",
        AuthenticityStatus.Failed => "AUTH_FAILED",
        AuthenticityStatus.Unavailable => "AUTH_UNAVAILABLE",
        _ => "AUTH_UNVERIFIABLE",
    };
}
